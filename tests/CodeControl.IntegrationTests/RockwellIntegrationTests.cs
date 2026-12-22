using System.Diagnostics;
using System.Net.Sockets;
using CodeControl.Application.Devices;
using CodeControl.Application.Values;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Rockwell;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using Shouldly;
using ProtocolType = CodeControl.Core.Devices.ProtocolType;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Driver EtherNet/IP contra o <c>ab_server</c>, simulador de CLP ControlLogix/Micro800 do próprio projeto
/// libplctag (pedidos CIP reais por TCP). Defina CODECONTROL_TEST_AB_SERVER com o caminho do executável
/// (o CI compila a partir do código-fonte da libplctag); sem ela, os testes são pulados.
/// </summary>
public sealed class RockwellIntegrationTests : IAsyncLifetime
{
    private readonly int _port = ModbusTcpTests.FreePort();
    private Process? _server;
    private TestEnvironment _env = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    public async ValueTask InitializeAsync()
    {
        var path = Environment.GetEnvironmentVariable("CODECONTROL_TEST_AB_SERVER");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Assert.Skip("Defina CODECONTROL_TEST_AB_SERVER com o caminho do ab_server da libplctag para testar EtherNet/IP.");
        }

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "--plc=ControlLogix", "--path=1,0", $"--port={_port}",
            "--tag=Velocidade:REAL[1]", "--tag=Contagem:DINT[10]", "--tag=Ligado:BOOL[1]",
            "--tag=Pressao:LREAL[1]", "--tag=Nivel:INT[1]", "--tag=Total:LINT[1]", "--tag=Receita:STRING[1]",
        })
        {
            start.ArgumentList.Add(argument);
        }

        _server = Process.Start(start)!;
        _server.OutputDataReceived += (_, _) => { };
        _server.ErrorDataReceived += (_, _) => { };
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();
        await WaitForPortAsync(_port);
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_env is not null)
        {
            await Runtime.StopAsync();
            await _env.DisposeAsync();
            TestEnvironment.DeleteDirectory(_env.Root);
        }

        if (_server is not null)
        {
            _server.Kill(entireProcessTree: true);
            await _server.WaitForExitAsync();
            _server.Dispose();
        }
    }

    [Fact]
    public async Task WritesThenReadsEveryType_ThroughTheEngine()
    {
        var device = await CreateDeviceAsync(_port);
        var vars = new Dictionary<string, Variable>
        {
            ["real"] = await AddAsync(device, "Velocidade", DataType.Float32),
            ["dint"] = await AddAsync(device, "Contagem[3]", DataType.Int32),
            ["bit"] = await AddAsync(device, "Contagem[3].1", DataType.Boolean, write: false),
            ["bool"] = await AddAsync(device, "Ligado", DataType.Boolean),
            ["lreal"] = await AddAsync(device, "Pressao", DataType.Float64),
            ["int"] = await AddAsync(device, "Nivel", DataType.Int16),
            ["lint"] = await AddAsync(device, "Total", DataType.Int64),
            ["text"] = await AddAsync(device, "Receita", DataType.String),
        };

        await Runtime.StartAsync();
        await Eventually.GetAsync(
            () => Runtime.GetVariableSnapshots().ToList(),
            s => s.Count == vars.Count && s.All(v => v.Quality == DataQuality.Good));

        var writer = _env.Get<ValueWriteService>();
        async Task Write(string key, VariableValue value) =>
            (await writer.WriteAsync(vars[key].Id, value, null)).Value.Success.ShouldBeTrue(key);

        await Write("real", VariableValue.FromNumber(12.5));
        await Write("dint", VariableValue.FromNumber(-6));
        await Write("bool", VariableValue.FromBoolean(true));
        await Write("lreal", VariableValue.FromNumber(1.000001));
        await Write("int", VariableValue.FromNumber(-300));
        await Write("lint", VariableValue.FromNumber(5_000_000_000));
        await Write("text", VariableValue.FromText("Receita A"));

        var snapshots = await Eventually.GetAsync(
            () => Runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId),
            s => s[vars["text"].Id].Value.Text == "Receita A" && s[vars["dint"].Id].Value.Number == -6 && s[vars["lint"].Id].Value.Number == 5_000_000_000);

        snapshots[vars["real"].Id].Value.Number.ShouldBe(12.5);
        snapshots[vars["bit"].Id].Value.Boolean.ShouldBeTrue(); // -6 = ...11111010: bit 1 ligado
        snapshots[vars["bool"].Id].Value.Boolean.ShouldBeTrue();
        snapshots[vars["lreal"].Id].Value.Number.ShouldBe(1.000001);
        snapshots[vars["int"].Id].Value.Number.ShouldBe(-300);

        var status = Runtime.GetDeviceStatuses().Single();
        status.State.ShouldBe(DeviceConnectionState.Connected);
        status.Endpoint.ShouldBe($"ControlLogix · 127.0.0.1:{_port} · caminho 1,0");
        status.Traffic.ShouldNotBeNull().Requests.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task MissingTagIsBad_OthersStayGood_AndConnectionTestReportsIt()
    {
        var device = await CreateDeviceAsync(_port);
        var good = await AddAsync(device, "Velocidade", DataType.Float32);
        var missing = await AddAsync(device, "NaoExiste", DataType.Int32);
        var wrongType = await AddAsync(device, "Nivel", DataType.Float64);

        var test = await _env.Get<ConnectionTester>().TestAsync(device, [good, missing, wrongType]);
        test.Success.ShouldBeTrue(test.Message);
        test.GoodValues.ShouldBe(1);
        test.BadValues.ShouldBe(2);

        var driver = _env.Get<IProtocolDriverRegistry>().Create(device);
        await using (driver)
        {
            await driver.ConnectAsync(CancellationToken.None);
            var results = await driver.ReadAsync([good, missing, wrongType], CancellationToken.None);
            results[0].Quality.ShouldBe(DataQuality.Good);
            results[1].Quality.ShouldBe(DataQuality.Bad);
            results[1].Error.ShouldNotBeNull().ShouldContain("NaoExiste");
            results[2].Error.ShouldNotBeNull().ShouldContain("LREAL");
        }
    }

    [Fact]
    public async Task OfflinePlc_FailsFastWithClearMessage()
    {
        var closedPort = ModbusTcpTests.FreePort();
        var device = await CreateDeviceAsync(closedPort, "CLP desligado");
        var variable = await AddAsync(device, "Velocidade", DataType.Float32);
        var test = await _env.Get<ConnectionTester>().TestAsync(device, [variable]);
        test.Success.ShouldBeFalse();
        test.Message.ShouldContain($"127.0.0.1:{closedPort}");
    }

    private static async Task WaitForPortAsync(int port)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port);
                return;
            }
            catch (SocketException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }
    }

    private async Task<Device> CreateDeviceAsync(int port, string name = "CompactLogix linha 1")
    {
        var device = new Device
        {
            Name = name,
            Protocol = ProtocolType.EtherNetIp,
            PollingIntervalMs = 200,
            TimeoutMs = 2000,
            ReconnectIntervalMs = 500,
            ConnectionSettingsJson = new RockwellDeviceSettings { Host = "127.0.0.1", Port = port, Family = RockwellPlcFamily.ControlLogix, Path = "1,0" }.Write(),
        };
        var result = await _env.Get<DeviceService>().CreateAsync(device);
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        return result.Value;
    }

    private async Task<Variable> AddAsync(Device device, string address, DataType type, bool write = true)
    {
        var variable = new Variable { DeviceId = device.Id, Name = $"{address} {type}", Address = address, DataType = type, Decimals = 6, AllowWrite = write };
        var result = await _env.Get<VariableService>().CreateAsync(variable);
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        return result.Value;
    }
}
