using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using CodeControl.Application.Devices;
using CodeControl.Application.Values;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Protocols.Modbus;
using CodeControl.Runtime.Drivers;
using FluentModbus;
using ProtocolType = CodeControl.Core.Devices.ProtocolType;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Driver Modbus próprio contra um servidor Modbus <b>independente</b> (FluentModbus, MIT), via TCP real
/// em 127.0.0.1 e via RTU numa porta serial em memória (com CRC e quadros reais).
/// </summary>
public sealed class ModbusTcpTests : IAsyncLifetime
{
    private readonly int _port = FreePort();
    private ModbusTcpServer _server = null!;
    private TestEnvironment _env = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    public async ValueTask InitializeAsync()
    {
        _server = new ModbusTcpServer();
        _server.AddUnit(1);
        _server.Start(new IPEndPoint(IPAddress.Loopback, _port));
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.StopAsync();
        _server.Dispose();
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task ReadsEveryType_InFewRequests_ThroughTheEngine()
    {
        SetHolding(0, 0xFF38);                        // Int16 -200
        SetHolding(1, 0x42F6, 0xE979);                // Float32 123.456 (ABCD)
        SetHolding(3, 0xE979, 0x42F6);                // Float32 123.456 (CDAB)
        SetHolding(10, 253);                          // UInt16 com fator 0,1 → 25,3
        SetHolding(20, 0x4F4B, 0x2D31, 0x0000);       // "OK-1"
        SetHolding(30, 0b0100);                       // bit 2 ligado
        SetInput(7, 0x0001, 0x0000);                  // Int32 65536
        _server.GetCoils(1)[0] = 0b0010_0000;          // bobina 5
        _server.GetDiscreteInputs(1)[0] = 0b0000_1000; // entrada 3

        var device = await CreateDeviceAsync();
        var vars = new Dictionary<string, Variable>
        {
            ["int16"] = await AddAsync(device, "HR:0", DataType.Int16),
            ["float"] = await AddAsync(device, "40002", DataType.Float32),
            ["cdab"] = await AddAsync(device, "HR:3@CDAB", DataType.Float32),
            ["scaled"] = await AddAsync(device, "HR:10", DataType.UInt16, v => { v.ScalingMode = ScalingMode.FactorOffset; v.Factor = 0.1; }),
            ["text"] = await AddAsync(device, "HR:20#3", DataType.String),
            ["bit"] = await AddAsync(device, "HR:30.2", DataType.Boolean),
            ["input"] = await AddAsync(device, "IR:7", DataType.Int32),
            ["coil"] = await AddAsync(device, "CO:5", DataType.Boolean),
            ["di"] = await AddAsync(device, "DI:3", DataType.Boolean),
        };

        await Runtime.StartAsync();
        var snapshots = await Eventually.GetAsync(
            () => Runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId),
            s => s.Count == vars.Count && s.Values.All(v => v.Quality == DataQuality.Good));

        snapshots[vars["int16"].Id].Value.Number.ShouldBe(-200);
        snapshots[vars["float"].Id].Value.Number.ShouldBe(123.456, tolerance: 1e-4);
        snapshots[vars["cdab"].Id].Value.Number.ShouldBe(123.456, tolerance: 1e-4);
        snapshots[vars["scaled"].Id].Value.Number.ShouldBe(25.3, tolerance: 1e-9);
        snapshots[vars["scaled"].Id].RawValue.ShouldBe(253);
        snapshots[vars["text"].Id].Value.Text.ShouldBe("OK-1");
        snapshots[vars["bit"].Id].Value.Boolean.ShouldBeTrue();
        snapshots[vars["input"].Id].Value.Number.ShouldBe(65536);
        snapshots[vars["coil"].Id].Value.Boolean.ShouldBeTrue();
        snapshots[vars["di"].Id].Value.Boolean.ShouldBeTrue();

        var status = Runtime.GetDeviceStatuses().Single();
        status.State.ShouldBe(DeviceConnectionState.Connected);
        status.Endpoint.ShouldBe($"127.0.0.1:{_port} · escravo 1");
        status.Traffic.ShouldNotBeNull().Requests.ShouldBeGreaterThan(0);
        status.Traffic.Timeouts.ShouldBe(0);
    }

    [Fact]
    public async Task GroupsContiguousRegisters_IntoOneRequestPerArea()
    {
        var device = await CreateDeviceAsync();
        var variables = new List<Variable>();
        for (var i = 0; i < 20; i++)
        {
            variables.Add(await AddAsync(device, $"HR:{i * 2}", DataType.Float32));
        }

        variables.Add(await AddAsync(device, "CO:0", DataType.Boolean));
        variables.Add(await AddAsync(device, "CO:7", DataType.Boolean));

        var driver = _env.Get<IProtocolDriverRegistry>().Create(device);
        await using (driver)
        {
            await driver.ConnectAsync(CancellationToken.None);
            var results = await driver.ReadAsync(variables, CancellationToken.None);
            results.Count.ShouldBe(22);
            results.ShouldAllBe(r => r.Quality == DataQuality.Good);
            var traffic = ((ITrafficReporter)driver).Traffic;
            traffic.Requests.ShouldBe(2); // 40 registradores numa leitura + 8 bobinas noutra
            traffic.Responses.ShouldBe(2);
        }
    }

    [Fact]
    public async Task IllegalAddressInsideABlock_SplitsTheBlock_OnlyTheMissingVariableIsBad()
    {
        // O "equipamento" não tem os registradores 4 a 6.
        _server.RequestValidator = (_, function, address, quantity) =>
            function == ModbusFunctionCode.ReadHoldingRegisters && address <= 6 && address + quantity - 1 >= 4
                ? ModbusExceptionCode.IllegalDataAddress
                : ModbusExceptionCode.OK;
        SetHolding(0, 11);
        SetHolding(8, 88);

        var device = await CreateDeviceAsync();
        var first = await AddAsync(device, "HR:0", DataType.UInt16);
        var missing = await AddAsync(device, "HR:5", DataType.UInt16);
        var last = await AddAsync(device, "HR:8", DataType.UInt16);

        var driver = _env.Get<IProtocolDriverRegistry>().Create(device);
        await using (driver)
        {
            await driver.ConnectAsync(CancellationToken.None);
            var results = (await driver.ReadAsync([first, missing, last], CancellationToken.None)).ToDictionary(r => r.VariableId);
            results[first.Id].RawValue.Number.ShouldBe(11);
            results[last.Id].RawValue.Number.ShouldBe(88);
            results[missing.Id].Quality.ShouldBe(DataQuality.Bad);
            results[missing.Id].Error.ShouldNotBeNull().ShouldContain("endereço inexistente");
            driver.IsConnected.ShouldBeTrue("exceção do equipamento não é perda de comunicação");

            // Próximo ciclo: já lê separado, sem repetir o pedido recusado.
            var before = ((ITrafficReporter)driver).Traffic;
            await driver.ReadAsync([first, missing, last], CancellationToken.None);
            var after = ((ITrafficReporter)driver).Traffic;
            (after.Requests - before.Requests).ShouldBe(3);
        }
    }

    [Fact]
    public async Task ControlledWrite_ReachesTheDevice_IsAudited_AndRespectsReadOnly()
    {
        var device = await CreateDeviceAsync();
        var setpoint = await AddAsync(device, "HR:100", DataType.Float32, v => v.AllowWrite = true);
        var scaled = await AddAsync(device, "HR:110", DataType.Int16, v => { v.AllowWrite = true; v.ScalingMode = ScalingMode.FactorOffset; v.Factor = 0.1; });
        var coil = await AddAsync(device, "CO:3", DataType.Boolean, v => v.AllowWrite = true);
        var readOnly = await AddAsync(device, "HR:120", DataType.UInt16);
        await Runtime.StartAsync();
        await Eventually.GetAsync(() => Runtime.GetDeviceStatuses().Single().State, s => s == DeviceConnectionState.Connected);

        var writer = _env.Get<ValueWriteService>();
        (await writer.WriteAsync(setpoint.Id, VariableValue.FromNumber(72.5), "70")).Value.Success.ShouldBeTrue();
        (await writer.WriteAsync(scaled.Id, VariableValue.FromNumber(-12.3), null)).Value.Success.ShouldBeTrue();
        (await writer.WriteAsync(coil.Id, VariableValue.FromBoolean(true), "Falso")).Value.Success.ShouldBeTrue();

        BinaryPrimitives.ReadSingleBigEndian(_server.GetHoldingRegisterBuffer(1)[200..204]).ShouldBe(72.5f);
        BinaryPrimitives.ReadInt16BigEndian(_server.GetHoldingRegisterBuffer(1)[220..222]).ShouldBe((short)-123);
        (_server.GetCoils(1)[0] & 0b1000).ShouldNotBe(0);

        var denied = await writer.WriteAsync(readOnly.Id, VariableValue.FromNumber(1), null);
        denied.IsFailure.ShouldBeTrue();
        denied.Errors[0].Message.ShouldContain("somente leitura");

        // O motor confere de novo, mesmo se chamado direto.
        (await Runtime.WriteValueAsync(readOnly.Id, VariableValue.FromNumber(1), "teste")).Success.ShouldBeFalse();

        var audit = await _env.Get<IAuditRepository>().ListRecentAsync(20);
        audit.Count(a => a.Action == "Escrever valor").ShouldBe(3);
        audit.First(a => a.Action == "Escrever valor" && a.Details!.Contains("70", StringComparison.Ordinal)).Details.ShouldNotBeNull().ShouldContain("gravado");
    }

    [Fact]
    public async Task ServerDown_DisconnectsVariables_AndReconnectsWhenItReturns()
    {
        SetHolding(0, 5);
        var device = await CreateDeviceAsync();
        var variable = await AddAsync(device, "HR:0", DataType.UInt16);
        await Runtime.StartAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single().Quality, q => q == DataQuality.Good);

        _server.Stop();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single().Quality, q => q == DataQuality.Disconnected);
        Runtime.GetDeviceStatuses().Single().State.ShouldBeOneOf(DeviceConnectionState.Reconnecting, DeviceConnectionState.Faulted);

        _server.Start(new IPEndPoint(IPAddress.Loopback, _port));
        SetHolding(0, 6);
        var back = await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(), s => s.Quality == DataQuality.Good, timeoutMs: 10_000);
        back.Value.Number.ShouldBe(6);
        back.VariableId.ShouldBe(variable.Id);
    }

    [Fact]
    public async Task ConnectionTest_RunsInTheEngine_AndReportsRefusedConnection()
    {
        var device = await CreateDeviceAsync();
        await AddAsync(device, "HR:0", DataType.UInt16);
        (await Runtime.TestConnectionAsync(device.Id)).Success.ShouldBeTrue();

        var nobody = await CreateDeviceAsync("Sem servidor", FreePort());
        var failed = await Runtime.TestConnectionAsync(nobody.Id);
        failed.Success.ShouldBeFalse();
        // Linux recusa na hora ("Falha: ..."); o Windows insiste no SYN por ~2 s e o timeout vence ("Sem resposta ...").
        failed.Message.ShouldSatisfyAllConditions(
            m => m.ShouldNotBeNullOrWhiteSpace(),
            m => (m.StartsWith("Falha", StringComparison.Ordinal) || m.StartsWith("Sem resposta", StringComparison.Ordinal)).ShouldBeTrue(m));
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void SetHolding(int address, params ushort[] values)
    {
        var buffer = _server.GetHoldingRegisterBuffer(1);
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buffer[((address + i) * 2)..], values[i]);
        }
    }

    private void SetInput(int address, params ushort[] values)
    {
        var buffer = _server.GetInputRegisterBuffer(1);
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buffer[((address + i) * 2)..], values[i]);
        }
    }

    private async Task<Device> CreateDeviceAsync(string name = "CLP Modbus", int? port = null)
    {
        var device = new Device
        {
            Name = name,
            Protocol = ProtocolType.ModbusTcp,
            PollingIntervalMs = 100,
            TimeoutMs = 1000,
            ReconnectIntervalMs = 500,
            ConnectionSettingsJson = new ModbusDeviceSettings { Host = "127.0.0.1", Port = port ?? _port, UnitId = 1 }.Write(),
        };
        var result = await _env.Get<DeviceService>().CreateAsync(device);
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        return result.Value;
    }

    private async Task<Variable> AddAsync(Device device, string address, DataType type, Action<Variable>? configure = null)
    {
        var variable = new Variable { DeviceId = device.Id, Name = $"{address} {type}", Address = address, DataType = type, Decimals = 3 };
        configure?.Invoke(variable);
        var result = await _env.Get<VariableService>().CreateAsync(variable);
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        return result.Value;
    }
}

/// <summary>Modbus RTU: dois escravos na mesma porta (fila única), quadros com CRC numa serial em memória.</summary>
public sealed class ModbusRtuTests : IAsyncLifetime
{
    private readonly MemorySerialLink _link = new();
    private ModbusRtuServer _server = null!;
    private TestEnvironment _env = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    public async ValueTask InitializeAsync()
    {
        _server = new ModbusRtuServer([1, 2], isAsynchronous: true);
        _server.Start(_link.ServerSide);
        _env = TestEnvironment.Create(configure: services => services.AddSingleton(new SerialPortHub(_ => _link.ClientSide)));
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.StopAsync();
        _server.Dispose();
        await _env.DisposeAsync();
        _link.Dispose();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task TwoSlavesOnTheSamePort_AreReadThroughOneSharedQueue()
    {
        BinaryPrimitives.WriteUInt16BigEndian(_server.GetHoldingRegisterBuffer(1), 1111);
        BinaryPrimitives.WriteUInt16BigEndian(_server.GetHoldingRegisterBuffer(2), 2222);
        BinaryPrimitives.WriteSingleBigEndian(_server.GetHoldingRegisterBuffer(2)[2..], 3.5f);

        var a = await CreateDeviceAsync("Inversor 1", unitId: 1);
        var b = await CreateDeviceAsync("Inversor 2", unitId: 2);
        var va = await AddAsync(a, "HR:0", DataType.UInt16);
        var vb = await AddAsync(b, "HR:0", DataType.UInt16);
        var vf = await AddAsync(b, "HR:1", DataType.Float32);

        await Runtime.StartAsync();
        var snapshots = await Eventually.GetAsync(
            () => Runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId),
            s => s.Count == 3 && s.Values.All(v => v.Quality == DataQuality.Good),
            timeoutMs: 10_000);

        snapshots[va.Id].Value.Number.ShouldBe(1111);
        snapshots[vb.Id].Value.Number.ShouldBe(2222);
        snapshots[vf.Id].Value.Number.ShouldBe(3.5);
        _env.Get<SerialPortHub>().UsageCount("COM7").ShouldBe(2);
        Runtime.GetDeviceStatuses().ShouldAllBe(s => s.Endpoint!.StartsWith("COM7 19200 8E1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DifferentLineSettings_OnTheSamePort_AreRejectedClearly()
    {
        var hub = _env.Get<SerialPortHub>();
        var first = hub.Acquire(Settings(1));
        try
        {
            var ex = Should.Throw<InvalidOperationException>(() => hub.Acquire(Settings(2) with { BaudRate = 9600 }));
            ex.Message.ShouldContain("mesma velocidade");
        }
        finally
        {
            first.Release();
        }

        hub.UsageCount("COM7").ShouldBe(0);
    }

    [Fact]
    public async Task SlaveThatDoesNotAnswer_TimesOut_AndCountsTheTimeout()
    {
        var silent = await CreateDeviceAsync("Escravo ausente", unitId: 9);
        var variable = await AddAsync(silent, "HR:0", DataType.UInt16);
        var driver = _env.Get<IProtocolDriverRegistry>().Create(silent);
        await using (driver)
        {
            await driver.ConnectAsync(CancellationToken.None);
            var ex = await Should.ThrowAsync<TimeoutException>(() => driver.ReadAsync([variable], CancellationToken.None));
            ex.Message.ShouldContain("escravo 9");
            ((ITrafficReporter)driver).Traffic.Timeouts.ShouldBe(1);
        }
    }

    private static ModbusDeviceSettings Settings(int unitId) => new()
    {
        PortName = "COM7",
        BaudRate = 19200,
        Parity = SerialParity.Even,
        UnitId = unitId,
    };

    private async Task<Device> CreateDeviceAsync(string name, int unitId)
    {
        var result = await _env.Get<DeviceService>().CreateAsync(new Device
        {
            Name = name,
            Protocol = ProtocolType.ModbusRtu,
            PollingIntervalMs = 100,
            TimeoutMs = 400,
            ReconnectIntervalMs = 500,
            ConnectionSettingsJson = Settings(unitId).Write(),
        });
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        return result.Value;
    }

    private async Task<Variable> AddAsync(Device device, string address, DataType type)
    {
        var result = await _env.Get<VariableService>().CreateAsync(new Variable { DeviceId = device.Id, Name = address + type, Address = address, DataType = type });
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        return result.Value;
    }
}

/// <summary>Par de portas seriais ligadas em memória (o que sai de uma chega na outra).</summary>
internal sealed class MemorySerialLink : IDisposable
{
    private readonly ByteQueue _toServer = new();
    private readonly ByteQueue _toClient = new();

    public MemorySerialLink()
    {
        ServerSide = new ServerPort(_toClient, _toServer);
        ClientSide = new ClientChannel(_toServer, _toClient);
    }

    public IModbusRtuSerialPort ServerSide { get; }

    public ISerialChannel ClientSide { get; }

    public void Dispose()
    {
        _toServer.Dispose();
        _toClient.Dispose();
    }

    private sealed class ByteQueue : IDisposable
    {
        private readonly ConcurrentQueue<byte> _bytes = new();
        private readonly SemaphoreSlim _available = new(0);

        public void Write(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                _bytes.Enqueue(buffer[offset + i]);
                _available.Release();
            }
        }

        public bool TryRead(out byte value, TimeSpan timeout)
        {
            value = 0;
            return _available.Wait(timeout) && _bytes.TryDequeue(out value);
        }

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await _available.WaitAsync(ct);
            _bytes.TryDequeue(out buffer[offset]);
            var read = 1;
            while (read < count && _available.Wait(0, CancellationToken.None))
            {
                _bytes.TryDequeue(out buffer[offset + read]);
                read++;
            }

            return read;
        }

        public void Dispose() => _available.Dispose();

        public void Clear()
        {
            while (_available.Wait(0))
            {
                _bytes.TryDequeue(out _);
            }
        }
    }

    private sealed class ServerPort(ByteQueue output, ByteQueue input) : IModbusRtuSerialPort
    {
        public string PortName => "memória";

        public bool IsOpen { get; private set; }

        public void Open() => IsOpen = true;

        public void Close() => IsOpen = false;

        public int Read(byte[] buffer, int offset, int count) => input.ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => input.ReadAsync(buffer, offset, count, token);

        public void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            output.Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }

    private sealed class ClientChannel(ByteQueue output, ByteQueue input) : ISerialChannel
    {
        public bool IsOpen { get; private set; }

        public void Open() => IsOpen = true;

        public void Close() => IsOpen = false;

        public void DiscardInput() => input.Clear();

        public void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);

        public void ReadExactly(byte[] buffer, int offset, int count, TimeSpan timeout)
        {
            for (var i = 0; i < count; i++)
            {
                if (!input.TryRead(out buffer[offset + i], timeout))
                {
                    throw new TimeoutException("Sem resposta na porta serial.");
                }
            }
        }

        public void Dispose() => IsOpen = false;
    }
}
