using System.Buffers.Binary;
using System.IO.Pipes;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Values;
using CodeControl.Infrastructure.Ipc;
using CodeControl.Infrastructure.Logging;
using CodeControl.Runtime;
using CodeControl.Runtime.Engine;
using CodeControl.Runtime.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Interface ↔ serviço por Named Pipes, com o servidor e o cliente reais (no Linux o .NET usa
/// sockets de domínio Unix por baixo; a lógica testada é a mesma do Windows).
/// </summary>
public sealed class PipeTests : IAsyncLifetime
{
    private readonly string _pipeName = "ccdh-test-" + Guid.NewGuid().ToString("N")[..12];
    private readonly InMemoryLogSink _serviceLogs = new();
    private TestEnvironment _env = null!;
    private RuntimePipeServer _server = null!;
    private PipeRuntimeClient? _client;

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create(configure: services =>
        {
            services.AddSingleton<ILogFeed>(_serviceLogs);
            services.AddRuntimePipeServer(o =>
            {
                o.PipeName = _pipeName;
                o.DataDirectory = "dados-do-servico";
            });
        });
        await _env.SignInAdminAsync();
        _server = _env.Get<RuntimePipeServer>();
        await _server.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        await _server.StopAsync(CancellationToken.None);
        await _env.Get<AcquisitionEngine>().StopAsync();
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private async Task<PipeRuntimeClient> ConnectClientAsync()
    {
        _client = new PipeRuntimeClient(
            new PipeRuntimeClientOptions
            {
                PipeName = _pipeName,
                PollInterval = TimeSpan.FromMilliseconds(100),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(300),
                CurrentUser = () => "admin",
            },
            NullLogger<PipeRuntimeClient>.Instance);
        await _client.ConnectAsync();
        return _client;
    }

    [Fact]
    public async Task MqttOperations_TravelThroughThePipe()
    {
        var client = await ConnectClientAsync();
        var mqtt = new PipeMqttRuntime(client);

        // Broker desligado por padrão: o estado chega pelo pipe com o motivo.
        var status = await mqtt.GetBrokerStatusAsync();
        status.Enabled.ShouldBeFalse();
        status.Running.ShouldBeFalse();
        status.ListenAddress.ShouldBe("127.0.0.1");

        var explorer = await mqtt.GetExplorerTopicsAsync(null, null, 100);
        explorer.Active.ShouldBeFalse();
        explorer.Error!.ShouldContain("desligado");

        var publish = await mqtt.PublishAsync(new MqttPublishRequest(null, "a/b", "1", 0, false), "admin");
        publish.Success.ShouldBeFalse();
        publish.Message.ShouldContain("desligado");

        var invalid = await mqtt.PublishAsync(new MqttPublishRequest(null, "a/#", "1", 0, false), "admin");
        invalid.Message.ShouldContain("curingas");
        (await mqtt.GetConnectionStatusesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Client_ControlsTheServiceEngine_AndReadsLiveValues()
    {
        var client = await ConnectClientAsync();
        client.IsConnected.ShouldBeTrue();
        client.HostKind.ShouldBe(RuntimeHostKind.Service);
        client.Server!.DataDirectory.ShouldBe("dados-do-servico");
        client.Server.ProtocolVersion.ShouldBe(RuntimeProtocol.Version);

        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        (await _env.Get<VariableService>().CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Temperatura"))).IsSuccess.ShouldBeTrue();
        await client.ReloadConfigurationAsync();

        await client.StartAsync();
        client.State.ShouldBe(AcquisitionState.Running);
        var snapshot = await Eventually.GetAsync(() => client.GetVariableSnapshots().SingleOrDefault(), s => s?.Quality == DataQuality.Good);
        snapshot!.Value.Number.ShouldBeInRange(800, 900);
        client.GetDeviceStatuses().Single().State.ShouldBe(DeviceConnectionState.Connected);

        // "Testar conexão" é executado pelo serviço, não pela interface.
        var test = await client.TestConnectionAsync(device.Id);
        test.Success.ShouldBeTrue(test.Message);

        await client.PauseAsync();
        client.State.ShouldBe(AcquisitionState.Paused);
        (await _env.Get<ISettingsRepository>().GetAsync(RuntimeHostedService.DesiredStateKey)).ShouldBe("Paused");

        await client.StopAsync();
        client.State.ShouldBe(AcquisitionState.Stopped);
        (await _env.Get<ISettingsRepository>().GetAsync(RuntimeHostedService.DesiredStateKey)).ShouldBe("Stopped");
        client.GetConnectionInfo().LastRoundTripMs.ShouldNotBeNull();
    }

    [Fact]
    public async Task Client_ShowsDisconnected_WhenServiceStops_AndReconnectsAlone()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        await _env.Get<VariableService>().CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Nível"));
        var client = await ConnectClientAsync();
        await client.StartAsync();
        await Eventually.GetAsync(() => client.GetVariableSnapshots().SingleOrDefault(), s => s?.Quality == DataQuality.Good);

        // Serviço para (ex.: reinício pelo Windows): o último valor não pode continuar parecendo atual.
        await _server.StopAsync(CancellationToken.None);
        await Eventually.GetAsync(() => client.IsConnected, connected => !connected);
        client.GetVariableSnapshots().Single().Quality.ShouldBe(DataQuality.Disconnected);
        client.HostDescription.ShouldContain("indisponível");
        await Should.ThrowAsync<InvalidOperationException>(() => client.PauseAsync());

        // Serviço volta: o cliente reconecta sozinho e os valores voltam a GOOD.
        _server = ActivatorUtilities.CreateInstance<RuntimePipeServer>(_env.Services);
        await _server.StartAsync(CancellationToken.None);
        await Eventually.GetAsync(() => client.IsConnected, connected => connected);
        client.GetConnectionInfo().Reconnects.ShouldBeGreaterThanOrEqualTo(1);
        await Eventually.GetAsync(() => client.GetVariableSnapshots().Single().Quality, q => q == DataQuality.Good);
    }

    [Fact]
    public async Task ServiceLogs_AppearInTheClientFeed()
    {
        using (var logger = new LoggerConfiguration().WriteTo.Sink(_serviceLogs).CreateLogger())
        {
            logger.ForContext("SourceContext", "CodeControl.Runtime.Engine").Information("Linha de teste {Numero}", 42);
        }

        var client = await ConnectClientAsync();
        var entry = await Eventually.GetAsync(() => client.Snapshot().FirstOrDefault(e => e.Message.Contains("Linha de teste", StringComparison.Ordinal)), e => e is not null);
        entry!.Category.ShouldBe("Serviço · Runtime");
        entry.Message.ShouldBe("Linha de teste 42");
    }

    [Fact]
    public async Task ServiceLogs_AreNotDuplicated_WhenCommandsAndPollingOverlap()
    {
        var client = await ConnectClientAsync();
        using (var logger = new LoggerConfiguration().WriteTo.Sink(_serviceLogs).CreateLogger())
        {
            logger.Information("Linha única");
        }

        // Cada comando faz um poll próprio, concorrente com o laço de polling de 100 ms.
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.ReloadConfigurationAsync()));
        await Task.Delay(400);
        client.Snapshot().Count(e => e.Message == "Linha única").ShouldBe(1);
    }

    [Fact]
    public async Task Probe_ReturnsServerInfo_OrNullWhenNoService()
    {
        (await PipeRuntimeClient.ProbeAsync(_pipeName, TimeSpan.FromSeconds(2)))!.HostDescription.ShouldNotBeNullOrEmpty();
        (await PipeRuntimeClient.ProbeAsync("ccdh-inexistente-" + Guid.NewGuid().ToString("N")[..8], TimeSpan.FromMilliseconds(300))).ShouldBeNull();
    }

    [Fact]
    public async Task IncompatibleProtocolVersion_IsRejectedWithClearMessage()
    {
        await using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(2000);
        await RuntimeProtocol.WriteAsync(pipe, new RuntimeRequest(99, 1, RuntimeCommand.Stop), CancellationToken.None);
        var response = await RuntimeProtocol.ReadAsync<RuntimeResponse>(pipe, CancellationToken.None);
        response!.Ok.ShouldBeFalse();
        response.Error.ShouldNotBeNull().ShouldContain("incompatível");
    }

    [Fact]
    public async Task OversizedMessage_ClosesOnlyThatClient()
    {
        await using (var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(2000);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, RuntimeProtocol.MaxMessageBytes + 1);
            await pipe.WriteAsync(header);
            await pipe.FlushAsync();
            var buffer = new byte[1];
            (await pipe.ReadAsync(buffer)).ShouldBe(0); // servidor encerrou a conexão
        }

        // O serviço continua atendendo outros clientes.
        (await PipeRuntimeClient.ProbeAsync(_pipeName, TimeSpan.FromSeconds(2))).ShouldNotBeNull();
    }

    [Fact]
    public async Task HostedService_RestoresLastRequestedState()
    {
        await _env.Get<ISettingsRepository>().SetAsync(RuntimeHostedService.DesiredStateKey, "Paused");
        var engine = _env.Get<AcquisitionEngine>();
        var hosted = new RuntimeHostedService(engine, new RuntimeOptions { AutoStart = true, RestoreLastState = true }, _env.Services);
        await hosted.StartAsync(CancellationToken.None);
        engine.State.ShouldBe(AcquisitionState.Paused);
        await hosted.StopAsync(CancellationToken.None);
        engine.State.ShouldBe(AcquisitionState.Stopped);
    }

    [Fact]
    public void VariableValues_SurviveTheJsonRoundTrip()
    {
        VariableValue[] values =
        [
            VariableValue.None, VariableValue.FromNumber(12.5), VariableValue.FromNumber(double.NaN),
            VariableValue.FromBoolean(true), VariableValue.FromText("ok"), VariableValue.FromDateTime(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero)),
        ];
        foreach (var value in values)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(value, RuntimeProtocol.Json);
            var back = System.Text.Json.JsonSerializer.Deserialize<VariableValue>(json, RuntimeProtocol.Json);
            back.Kind.ShouldBe(value.Kind);
            back.Format(2, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(value.Format(2, System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
