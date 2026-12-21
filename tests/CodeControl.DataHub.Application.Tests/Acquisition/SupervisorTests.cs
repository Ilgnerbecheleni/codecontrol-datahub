using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Acquisition;

public sealed class SupervisorTests : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);
    private readonly FakeTimeProvider _time = new();
    private readonly FakeConnectorFactory _factory = new();
    private readonly RecordingIngestor _ingestor = new();
    private readonly AcquisitionOptions _options = new()
    {
        ReconnectBaseDelay = TimeSpan.FromSeconds(1),
        ReconnectMaxDelay = TimeSpan.FromSeconds(8),
        MaxReconnectAttempts = 3,
        FaultedCooldown = TimeSpan.FromMinutes(1),
        JitterRatio = 0,
    };

    private readonly DeviceSupervisor _sut;

    public SupervisorTests() =>
        _sut = new DeviceSupervisor(_factory, _ingestor, new BackoffPolicy(_options), _time, NullLoggerFactory.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _sut.DisposeAsync();

    [Fact]
    public async Task ActiveDevice_IsPolledEveryInterval()
    {
        var device = Snapshots.Modbus(interval: TimeSpan.FromSeconds(1));

        await _sut.ReconcileAsync([device], Ct);
        await Eventually.True(() => Connector(device).ReadCalls == 1, "leitura inicial");
        await Eventually.AdvanceUntil(_time, Tick, () => Connector(device).ReadCalls == 3, "duas leituras periódicas");

        _ingestor.For(device.Id).Count.ShouldBeGreaterThanOrEqualTo(6); // 2 variáveis × 3 leituras
        _ingestor.For(device.Id).ShouldAllBe(r => r.Quality == Quality.Good);
        State(device).Status.ShouldBe(ConnectorStatus.Connected);
    }

    [Fact]
    public async Task ConnectFailure_RetriesWithBackoff_ThenRecovers()
    {
        var device = Snapshots.Modbus();
        _factory.Configure = (_, c) => c.OnConnect = n => n <= 2 ? new IOException("recusado") : null;

        await _sut.ReconcileAsync([device], Ct);
        await Eventually.True(() => State(device).Status == ConnectorStatus.Reconnecting, "primeira falha");
        State(device).LastError.ShouldBe("recusado");

        await Eventually.AdvanceUntil(_time, Tick, () => State(device).Status == ConnectorStatus.Connected, "reconectar");

        Connector(device).ConnectCalls.ShouldBe(3);
        State(device).ReconnectAttempts.ShouldBe(0);
        _ingestor.For(device.Id).ShouldContain(r => r.Quality == Quality.Bad); // falhas viram leituras Bad
    }

    [Fact]
    public async Task ExhaustedAttempts_GoesFaulted_ThenRetriesAfterCooldown()
    {
        var device = Snapshots.Modbus();
        _factory.Configure = (_, c) => c.OnConnect = _ => new IOException("offline");

        await _sut.ReconcileAsync([device], Ct);
        await Eventually.AdvanceUntil(_time, Tick, () => State(device).Status == ConnectorStatus.Faulted, "esgotar tentativas");
        var callsWhenFaulted = Connector(device).ConnectCalls;

        callsWhenFaulted.ShouldBe(_options.MaxReconnectAttempts + 1);
        await Eventually.AdvanceUntil(_time, TimeSpan.FromSeconds(5), () => Connector(device).ConnectCalls > callsWhenFaulted, "após cooldown");
    }

    [Fact]
    public async Task ReadException_PublishesBadAndReconnects()
    {
        var device = Snapshots.Modbus();
        _factory.Configure = (_, c) => c.OnRead = n => n == 2 ? new IOException("socket fechado") : null;

        await _sut.ReconcileAsync([device], Ct);
        await Eventually.AdvanceUntil(_time, Tick, () => Connector(device).ConnectCalls == 2, "reconexão após erro de leitura");

        _ingestor.For(device.Id).ShouldContain(r => r.Quality == Quality.Bad);
    }

    [Fact]
    public async Task FailingDevice_DoesNotAffectOthers()
    {
        var healthy = Snapshots.Modbus("ok");
        var broken = Snapshots.Modbus("quebrado");
        var unsupported = Snapshots.Modbus("mqtt", protocol: ProtocolType.Mqtt);
        _factory.Configure = (id, c) =>
        {
            if (id == broken.Id)
            {
                c.OnRead = _ => new InvalidOperationException("bug no driver");
            }
        };

        await _sut.ReconcileAsync([healthy, broken, unsupported], Ct);
        await Eventually.AdvanceUntil(_time, Tick, () => Connector(healthy).ReadCalls >= 5, "device saudável segue lendo");

        State(healthy).Status.ShouldBe(ConnectorStatus.Connected);
        _ingestor.For(healthy.Id).ShouldAllBe(r => r.Quality == Quality.Good);
        State(unsupported).Status.ShouldBe(ConnectorStatus.Faulted);
        State(unsupported).LastError!.ShouldContain("Mqtt");
        _ingestor.For(broken.Id).ShouldContain(r => r.Quality == Quality.Bad);
    }

    [Fact]
    public async Task IngestorFailure_DoesNotStopPolling()
    {
        var device = Snapshots.Modbus();
        _ingestor.OnIngest = () => new InvalidOperationException("banco fora");

        await _sut.ReconcileAsync([device], Ct);
        await Eventually.AdvanceUntil(_time, Tick, () => Connector(device).ReadCalls >= 3, "segue lendo");

        Connector(device).ConnectCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Reconcile_StopsRemoved_AndRestartsChanged()
    {
        var a = Snapshots.Modbus("a");
        var b = Snapshots.Modbus("b");
        await _sut.ReconcileAsync([a, b], Ct);
        await Eventually.True(() => Connector(a).ReadCalls >= 1 && Connector(b).ReadCalls >= 1);

        var bChanged = new DeviceSnapshot(b.Id, b.Name, b.Protocol, TimeSpan.FromSeconds(10), b.Connection, b.Variables);
        await _sut.ReconcileAsync([bChanged], Ct);

        // O worker cria o conector na própria Task, então esperamos o novo conector aparecer.
        await Eventually.True(() => _factory.CreatedFor(b.Id).Count == 2, "worker de b reiniciado");
        Connector(a).Disposed.ShouldBeTrue();
        _factory.CreatedFor(b.Id)[0].Disposed.ShouldBeTrue();
        _sut.GetStatuses().ShouldHaveSingleItem().DeviceId.ShouldBe(b.Id.Value);
    }

    [Fact]
    public async Task Reconcile_SameSnapshot_KeepsWorker()
    {
        var a = Snapshots.Modbus("a");
        await _sut.ReconcileAsync([a], Ct);
        await Eventually.True(() => Connector(a).ReadCalls >= 1, "worker rodando");

        await _sut.ReconcileAsync([a], Ct);
        await Task.Delay(50, Ct);

        _factory.CreatedFor(a.Id).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Write_GoesThroughConnectedWorker()
    {
        var device = Snapshots.Modbus();
        await _sut.ReconcileAsync([device], Ct);
        await Eventually.True(() => State(device).Status == ConnectorStatus.Connected);

        var ok = await _sut.WriteAsync(device.Id, device.Variables[0].Id, ReadingValue.FromNumber(5), Ct);
        var unknownVar = await _sut.WriteAsync(device.Id, VariableId.New(), ReadingValue.FromNumber(5), Ct);
        var notRunning = await _sut.WriteAsync(DeviceId.New(), device.Variables[0].Id, ReadingValue.FromNumber(5), Ct);

        ok.IsSuccess.ShouldBeTrue();
        Connector(device).Writes.ShouldHaveSingleItem();
        unknownVar.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.NotFound);
        notRunning.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.Conflict);
    }

    private FakeConnector Connector(DeviceSnapshot device) =>
        _factory.CreatedFor(device.Id) is { Count: > 0 } created ? created[^1] : new FakeConnector();

    private DeviceConnectionState State(DeviceSnapshot device) =>
        _sut.GetStatuses().Single(s => s.DeviceId == device.Id.Value);
}
