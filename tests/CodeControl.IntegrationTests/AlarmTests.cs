using CodeControl.Alarms;
using CodeControl.Application.Alarms;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Motor de alarmes (etapa 7) com banco de verdade (config.db + events.db), relógio manual e canal de e-mail falso:
/// eventos, persistência dos ativos, reconhecimento, notificação com novas tentativas e anti-repetição.
/// </summary>
public sealed class AlarmTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;
    private Guid _deviceId;
    private Guid _variableId;
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.Zero));
    private readonly FakeInputs _inputs = new();
    private readonly FakeChannel _channel = new();

    private AlarmConfigurationService Config => _env.Get<AlarmConfigurationService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        _deviceId = device.Id;
        _inputs.DeviceId = device.Id;
        _variableId = (await _env.Get<VariableService>().CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Temperatura"))).Value.Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private (AlarmEngine Engine, NotificationDispatcher Dispatcher) CreateEngine()
    {
        var db = new EventDatabase(Path.Combine(_env.Root, "alarms", "events.db"));
        db.Initialize();
        var dispatcher = new NotificationDispatcher(db, [_channel], new SmtpSettingsProvider(_env.Get<ISettingsRepository>()), _clock, NullLogger<NotificationDispatcher>.Instance);
        var engine = new AlarmEngine(
            db, _env.Get<IAlarmRepository>(), _env.Get<INotificationGroupRepository>(), _env.Get<IVariableRepository>(), _env.Get<IDeviceRepository>(),
            _inputs, dispatcher, _ => Task.FromResult(new SystemReadings(null, null)), new AlarmOptions { Directory = _env.Root }, _clock, NullLoggerFactory.Instance);
        return (engine, dispatcher);
    }

    private void Sample(AlarmEngine engine, double value, DataQuality quality = DataQuality.Good)
    {
        engine.OnSample(new AcquiredSample(_variableId, _deviceId, VariableValue.FromNumber(value), value, quality, _clock.GetUtcNow(), null));
        engine.ProcessPendingSamples();
    }

    private async Task<AlarmDefinition> SaveHighAlarmAsync(Action<AlarmDefinition>? configure = null)
    {
        var alarm = new AlarmDefinition
        {
            Name = "Temperatura alta",
            Kind = AlarmKind.High,
            VariableId = _variableId,
            Limit = 900,
            Hysteresis = 5,
            Priority = AlarmPriority.High,
            Message = "Alarme de temperatura alta - {DeviceName}: {Value} (limite {Limit})",
        };
        configure?.Invoke(alarm);
        var saved = await Config.SaveAlarmAsync(alarm);
        saved.IsSuccess.ShouldBeTrue(saved.ErrorMessage);
        return saved.Value;
    }

    [Fact]
    public async Task ActivationAcknowledgementAndNormalizationAreRecordedWithUserAndDuration()
    {
        await SaveHighAlarmAsync();
        var (engine, _) = CreateEngine();
        await engine.ReloadAsync();

        Sample(engine, 880);
        (await engine.GetActiveAsync()).ShouldBeEmpty();
        Sample(engine, 951);
        var active = (await engine.GetActiveAsync()).ShouldHaveSingleItem();
        active.State.ShouldBe(AlarmState.ActiveUnacknowledged);
        active.Source.ShouldBe("Forno 01 · Temperatura");
        active.ValueAtActivation.ShouldBe("951,00 °C");
        active.Message.ShouldBe("Alarme de temperatura alta - Forno 01: 951,00 °C (limite 900)");

        _clock.Advance(TimeSpan.FromSeconds(30));
        var ack = await engine.AcknowledgeAsync(null, "operador", "conferido");
        ack.Success.ShouldBeTrue();
        (await engine.GetActiveAsync()).Single().State.ShouldBe(AlarmState.ActiveAcknowledged);

        _clock.Advance(TimeSpan.FromSeconds(90));
        Sample(engine, 897);
        (await engine.GetActiveAsync()).ShouldNotBeEmpty("dentro da histerese (900 − 5) continua ativo");
        Sample(engine, 894);
        (await engine.GetActiveAsync()).ShouldBeEmpty();

        var events = (await engine.QueryEventsAsync(new AlarmEventQuery(_clock.GetUtcNow().AddHours(-1), _clock.GetUtcNow().AddHours(1)))).Events;
        events.Select(e => e.Type).ShouldBe([AlarmEventType.Normalized, AlarmEventType.Acknowledged, AlarmEventType.Activated]);
        events[1].User.ShouldBe("operador");
        events[1].Message!.ShouldContain("conferido");
        events[0].DurationMs.ShouldBe(120_000);
        events[2].Value.ShouldBe("951,00 °C");
    }

    [Fact]
    public async Task ActiveAlarmsSurviveEngineRestart()
    {
        await SaveHighAlarmAsync();
        var (first, _) = CreateEngine();
        await first.ReloadAsync();
        Sample(first, 960);
        (await first.GetActiveAsync()).ShouldHaveSingleItem();

        var (second, _) = CreateEngine();
        await second.ReloadAsync();
        var restored = (await second.GetActiveAsync()).ShouldHaveSingleItem();
        restored.State.ShouldBe(AlarmState.ActiveUnacknowledged);
        restored.ValueAtActivation.ShouldBe("960,00 °C");
        Sample(second, 960);
        (await second.QueryEventsAsync(new AlarmEventQuery(_clock.GetUtcNow().AddHours(-1), _clock.GetUtcNow().AddHours(1)))).Events
            .Count(e => e.Type == AlarmEventType.Activated).ShouldBe(1, "reiniciar não gera ativação duplicada");
    }

    [Fact]
    public async Task ActivationDelayIsEvaluatedByTimeEvenWithoutNewSamples()
    {
        await SaveHighAlarmAsync(a => a.ActivationDelaySeconds = 10);
        var (engine, _) = CreateEngine();
        await engine.ReloadAsync();
        Sample(engine, 950);
        _clock.Advance(TimeSpan.FromSeconds(9));
        await engine.TickAsync();
        (await engine.GetActiveAsync()).ShouldBeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(2));
        await engine.TickAsync();
        (await engine.GetActiveAsync()).ShouldHaveSingleItem("o atraso venceu sem nova leitura");
    }

    [Fact]
    public async Task BadQualityNeverActivatesOrNormalizes()
    {
        await SaveHighAlarmAsync();
        var (engine, _) = CreateEngine();
        await engine.ReloadAsync();
        Sample(engine, 999, DataQuality.Bad);
        (await engine.GetActiveAsync()).ShouldBeEmpty();
        Sample(engine, 999);
        Sample(engine, 0, DataQuality.Bad);
        (await engine.GetActiveAsync()).ShouldHaveSingleItem("leitura ruim não normaliza o alarme");
    }

    [Fact]
    public async Task NotificationIsQueuedRetriedAndThrottled()
    {
        var group = (await Config.SaveGroupAsync(new NotificationGroup { Name = "Manutenção", Recipients = ["manut@empresa.com.br", "chefe@empresa.com.br"] })).Value;
        await SaveHighAlarmAsync(a =>
        {
            a.NotificationGroupId = group.Id;
            a.NotifyOnNormalization = true;
            a.MinNotificationIntervalMinutes = 10;
            a.Subject = "Alarme de temperatura alta - {DeviceName}";
        });
        var (engine, dispatcher) = CreateEngine();
        await engine.ReloadAsync();

        Sample(engine, 950);
        _channel.Next = new DeliveryResult(false, true, "Servidor ocupado");
        (await dispatcher.RunOnceAsync()).ShouldBe(1);
        var pending = (await engine.GetNotificationsAsync(10)).ShouldHaveSingleItem();
        pending.Status.ShouldBe(NotificationStatus.Pending);
        pending.Attempts.ShouldBe(1);
        pending.Subject.ShouldBe("Alarme de temperatura alta - Forno 01");
        pending.LastError.ShouldBe("Servidor ocupado");

        (await dispatcher.RunOnceAsync()).ShouldBe(0, "a nova tentativa espera o intervalo");
        _clock.Advance(TimeSpan.FromMinutes(1));
        _channel.Next = DeliveryResult.Ok;
        (await dispatcher.RunOnceAsync()).ShouldBe(1);
        (await engine.GetNotificationsAsync(10)).Single().Status.ShouldBe(NotificationStatus.Sent);
        _channel.Sent.Last().Recipients.ShouldBe(["manut@empresa.com.br", "chefe@empresa.com.br"]);
        _channel.Sent.Last().Body.ShouldContain("Valor atual: 950,00 °C");

        // Normaliza e volta a ativar logo em seguida: o evento fica no histórico, o e-mail é segurado (anti-repetição).
        Sample(engine, 800);
        Sample(engine, 950);
        (await engine.GetNotificationsAsync(10)).Count.ShouldBe(1);
        (await engine.QueryEventsAsync(new AlarmEventQuery(_clock.GetUtcNow().AddHours(-1), _clock.GetUtcNow().AddHours(1)))).Events.Count.ShouldBe(3);

        var summary = await engine.GetSummaryAsync();
        summary.Active.ShouldBe(1);
        summary.HighestUnacknowledged.ShouldBe(AlarmPriority.High);
    }

    [Fact]
    public async Task PermanentFailureStopsAndCanBeRequeued()
    {
        var group = (await Config.SaveGroupAsync(new NotificationGroup { Name = "Turno", Recipients = ["turno@empresa.com.br"] })).Value;
        await SaveHighAlarmAsync(a => a.NotificationGroupId = group.Id);
        var (engine, dispatcher) = CreateEngine();
        await engine.ReloadAsync();
        Sample(engine, 950);
        _channel.Next = new DeliveryResult(false, false, "Senha recusada");
        await dispatcher.RunOnceAsync();
        (await engine.GetNotificationsAsync(10)).Single().Status.ShouldBe(NotificationStatus.Failed);
        (await engine.GetSummaryAsync()).FailedNotifications.ShouldBe(1);

        (await engine.RetryFailedNotificationsAsync("admin")).Count.ShouldBe(1);
        _channel.Next = DeliveryResult.Ok;
        await dispatcher.RunOnceAsync();
        (await engine.GetNotificationsAsync(10)).Single().Status.ShouldBe(NotificationStatus.Sent);
    }

    [Fact]
    public async Task HourlyLimitPostponesInsteadOfDropping()
    {
        await _env.Get<ISettingsRepository>().SetAsync(SmtpSettings.SettingsKey, """{"enabled":true,"host":"smtp.x.com","port":587,"fromAddress":"a@x.com","maxPerHour":1}""");
        var group = (await Config.SaveGroupAsync(new NotificationGroup { Name = "Turno", Recipients = ["turno@empresa.com.br"] })).Value;
        await SaveHighAlarmAsync(a =>
        {
            a.NotificationGroupId = group.Id;
            a.NotifyOnNormalization = true;
            a.MinNotificationIntervalMinutes = 0;
        });
        var (engine, dispatcher) = CreateEngine();
        await engine.ReloadAsync();
        Sample(engine, 950);
        Sample(engine, 800);
        await dispatcher.RunOnceAsync();
        var list = await engine.GetNotificationsAsync(10);
        list.Count(n => n.Status == NotificationStatus.Sent).ShouldBe(1);
        list.Count(n => n.Status == NotificationStatus.Pending).ShouldBe(1, "acima do limite por hora a notificação espera, não some");
    }

    [Fact]
    public async Task StaleAndCommunicationLossUseTimeAndDeviceState()
    {
        await SaveHighAlarmAsync(a =>
        {
            a.Name = "Temperatura sem atualização";
            a.Kind = AlarmKind.Stale;
            a.Limit = 30;
        });
        (await Config.SaveAlarmAsync(new AlarmDefinition { Name = "Forno sem comunicação", Kind = AlarmKind.CommunicationLoss, DeviceId = _deviceId, ActivationDelaySeconds = 5 })).IsSuccess.ShouldBeTrue();
        var (engine, _) = CreateEngine();
        await engine.ReloadAsync();

        await engine.TickAsync();
        (await engine.GetActiveAsync()).ShouldBeEmpty("com a aquisição parada nada é avaliado por tempo");

        _inputs.State = AcquisitionState.Running;
        _inputs.DeviceState = DeviceConnectionState.Connected;
        await engine.TickAsync();
        Sample(engine, 850);
        _clock.Advance(TimeSpan.FromSeconds(31));
        _inputs.DeviceState = DeviceConnectionState.Reconnecting;
        await engine.TickAsync();
        (await engine.GetActiveAsync()).Select(a => a.Name).ShouldBe(["Temperatura sem atualização"]);
        _clock.Advance(TimeSpan.FromSeconds(6));
        await engine.TickAsync();
        (await engine.GetActiveAsync()).Count.ShouldBe(2);

        Sample(engine, 851);
        _inputs.DeviceState = DeviceConnectionState.Connected;
        await engine.TickAsync();
        (await engine.GetActiveAsync()).All(a => a.State == AlarmState.NormalUnacknowledged).ShouldBeTrue();
    }

    [Fact]
    public async Task DeletingAnActiveAlarmClosesItWithAnEvent()
    {
        var alarm = await SaveHighAlarmAsync();
        var (engine, _) = CreateEngine();
        await engine.ReloadAsync();
        Sample(engine, 950);
        (await Config.DeleteAlarmAsync(alarm.Id)).IsSuccess.ShouldBeTrue();
        await engine.ReloadAsync();
        (await engine.GetActiveAsync()).ShouldBeEmpty();
        var events = (await engine.QueryEventsAsync(new AlarmEventQuery(_clock.GetUtcNow().AddHours(-1), _clock.GetUtcNow().AddHours(1)))).Events;
        events[0].Type.ShouldBe(AlarmEventType.Normalized);
        events[0].Message.ShouldBe("Alarme desativado ou excluído do cadastro.");
    }

    [Fact]
    public async Task SmtpPasswordIsProtectedAndNeverReturnedInPlainText()
    {
        var saved = await Config.SaveSmtpAsync(
            new SmtpSettings { Enabled = true, Host = "smtp.empresa.com", Port = 587, FromAddress = "datahub@empresa.com", User = "datahub" },
            Application.Mqtt.SecretUpdate.Set("S3nha#Forte"));
        saved.IsSuccess.ShouldBeTrue(saved.ErrorMessage);
        var raw = await _env.Get<ISettingsRepository>().GetAsync(SmtpSettings.SettingsKey);
        raw!.ShouldNotContain("S3nha#Forte");
        var reloaded = await Config.GetSmtpAsync();
        _env.Get<ISecretProtector>().Unprotect(reloaded.ProtectedPassword!).ShouldBe("S3nha#Forte");

        (await Config.SaveSmtpAsync(reloaded, Application.Mqtt.SecretUpdate.Keep)).Value.ProtectedPassword.ShouldBe(reloaded.ProtectedPassword);
    }

    [Fact]
    public async Task GroupInUseCannotBeDeletedAndInvalidEmailsAreRejected()
    {
        (await Config.SaveGroupAsync(new NotificationGroup { Name = "X", Recipients = ["nao-e-email"] })).IsFailure.ShouldBeTrue();
        var group = (await Config.SaveGroupAsync(new NotificationGroup { Name = "Turno A", Recipients = ["a@empresa.com"] })).Value;
        await SaveHighAlarmAsync(a => a.NotificationGroupId = group.Id);
        var delete = await Config.DeleteGroupAsync(group.Id);
        delete.IsFailure.ShouldBeTrue();
        delete.ErrorMessage.ShouldContain("Temperatura alta");
    }

    [Fact]
    public async Task EndToEnd_SimulatedAcquisitionRaisesAlarmThroughTheSampleSink()
    {
        var root = Path.Combine(Path.GetTempPath(), "ccdh-tests", Guid.NewGuid().ToString("N"));
        await using var env = TestEnvironment.Create(root, s => s.AddAlarms(new AlarmOptions { Directory = Path.Combine(root, "alarms") }));
        try
        {
            await env.SignInAdminAsync();
            var device = (await env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice("Caldeira"))).Value;
            var variable = (await env.Get<VariableService>().CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Pressão", new SimulatorSignalSettings(SimulatorSignalType.Constant, 12, 12, 1)))).Value;
            (await env.Get<AlarmConfigurationService>().SaveAlarmAsync(new AlarmDefinition { Name = "Pressão alta", Kind = AlarmKind.High, VariableId = variable.Id, Limit = 10 })).IsSuccess.ShouldBeTrue();

            var engine = env.Get<AlarmEngine>();
            await engine.StartAsync(CancellationToken.None);
            await env.Get<IRuntimeClient>().StartAsync();
            var active = await Eventually.GetAsync(() => engine.GetActiveAsync().GetAwaiter().GetResult(), a => a.Count == 1, 8000, a => $"{a.Count} ativo(s)");
            active[0].Name.ShouldBe("Pressão alta");
            active[0].Source.ShouldBe("Caldeira · Pressão");
            await env.Get<IRuntimeClient>().StopAsync();
            await engine.StopAsync(CancellationToken.None);
        }
        finally
        {
            TestEnvironment.DeleteDirectory(root);
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeInputs : IAlarmInputs
    {
        public AcquisitionState State { get; set; } = AcquisitionState.Stopped;

        public DeviceConnectionState DeviceState { get; set; } = DeviceConnectionState.Disconnected;

        public Guid DeviceId { get; set; }

        public event EventHandler? ConfigurationReloaded
        {
            add { }
            remove { }
        }

        public IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses() =>
            [new DeviceRuntimeStatus(DeviceId, "Forno 01", Core.Devices.ProtocolType.Simulator, DeviceState, null, null, 0, 0, DeviceState == DeviceConnectionState.Connected ? null : "Tempo esgotado")];
    }

    private sealed class FakeChannel : INotificationChannel
    {
        public string Name => EmailChannel.ChannelName;

        public DeliveryResult Next { get; set; } = DeliveryResult.Ok;

        public List<(IReadOnlyList<string> Recipients, string Subject, string Body)> Sent { get; } = [];

        public Task<DeliveryResult> SendAsync(IReadOnlyList<string> recipients, string subject, string body, string? attachmentPath, CancellationToken ct)
        {
            if (Next.Success)
            {
                Sent.Add((recipients, subject, body));
            }

            return Task.FromResult(Next);
        }
    }
}
