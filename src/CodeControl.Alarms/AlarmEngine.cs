using System.Globalization;
using System.Threading.Channels;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace CodeControl.Alarms;

public sealed class AlarmOptions
{
    public required string Directory { get; init; }

    /// <summary>Frequência da avaliação por tempo (atrasos, sem atualização, comunicação).</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Alarmes de sistema (banco, MQTT, disco, buffer) são checados a cada N avaliações.</summary>
    public int SystemCheckEveryTicks { get; init; } = 5;

    public int EventRetentionDays { get; init; } = 365;
}

/// <summary>O que o motor de alarmes precisa do motor de aquisição (uma interface pequena para testar sem drivers).</summary>
public interface IAlarmInputs
{
    AcquisitionState State { get; }

    IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses();

    event EventHandler? ConfigurationReloaded;
}

/// <summary>
/// Liga o motor de alarmes ao motor de aquisição. O motor é resolvido só no primeiro uso: ele recebe a lista de
/// receptores de amostras (que inclui o motor de alarmes), então resolver no construtor criaria um ciclo.
/// </summary>
internal sealed class AcquisitionAlarmInputs(Func<AcquisitionEngine> resolve) : IAlarmInputs
{
    private readonly Lazy<AcquisitionEngine> _engine = new(resolve);

    public AcquisitionState State => _engine.Value.State;

    public event EventHandler? ConfigurationReloaded
    {
        add => _engine.Value.ConfigurationReloaded += value;
        remove => _engine.Value.ConfigurationReloaded -= value;
    }

    public IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses() => _engine.Value.GetDeviceStatuses();
}

/// <summary>Estado de banco/MQTT/disco para os alarmes de sistema (lido do armazenamento e do MQTT do motor).</summary>
public sealed record SystemReadings(StorageStatus? Storage, IReadOnlyList<MqttConnectionStatus>? Mqtt);

/// <summary>
/// Motor de alarmes (seção 22). Recebe cada amostra do motor de aquisição sem bloquear (fila), avalia condições com
/// histerese e atrasos, grava eventos e a lista de ativos no events.db e coloca notificações na fila de envio.
/// Roda no serviço do Windows: alarmes continuam valendo com a interface fechada.
/// </summary>
public sealed partial class AlarmEngine : IAcquisitionSampleSink, IAlarmRuntime, IHostedService, IAsyncDisposable
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private readonly EventDatabase _db;
    private readonly IAlarmRepository _alarms;
    private readonly INotificationGroupRepository _groups;
    private readonly IVariableRepository _variables;
    private readonly IDeviceRepository _devices;
    private readonly IAlarmInputs _inputs;
    private readonly NotificationDispatcher _dispatcher;
    private readonly Func<CancellationToken, Task<SystemReadings>> _systemReadings;
    private readonly AlarmOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Channel<AcquiredSample> _samples = Channel.CreateBounded<AcquiredSample>(
        new BoundedChannelOptions(20_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private Dictionary<Guid, AlarmTracker> _trackers = [];
    private Dictionary<Guid, List<AlarmTracker>> _byVariable = [];
    private readonly Dictionary<Guid, bool?> _lastCondition = [];
    private readonly Dictionary<Guid, string?> _lastSource = [];
    private readonly Dictionary<Guid, DateTimeOffset> _lastGood = [];
    private Dictionary<Guid, Variable> _variableMap = [];
    private Dictionary<Guid, Device> _deviceMap = [];
    private Dictionary<Guid, NotificationGroup> _groupMap = [];
    private bool _restored;
    private DateTimeOffset? _runningSince;
    private DateTimeOffset _lastRetention = DateTimeOffset.MinValue;
    private long _ticks;
    private long _dropped;
    private string? _lastError;
    private CancellationTokenSource? _stop;
    private Task? _sampleLoop;
    private Task? _tickLoop;
    private Task? _dispatchLoop;
    private int _disposed;

    public AlarmEngine(
        EventDatabase db,
        IAlarmRepository alarms,
        INotificationGroupRepository groups,
        IVariableRepository variables,
        IDeviceRepository devices,
        IAlarmInputs inputs,
        NotificationDispatcher dispatcher,
        Func<CancellationToken, Task<SystemReadings>> systemReadings,
        AlarmOptions options,
        TimeProvider clock,
        ILoggerFactory loggerFactory)
    {
        _db = db;
        _alarms = alarms;
        _groups = groups;
        _variables = variables;
        _devices = devices;
        _inputs = inputs;
        _dispatcher = dispatcher;
        _systemReadings = systemReadings;
        _options = options;
        _clock = clock;
        _logger = loggerFactory.CreateLogger<AlarmEngine>();
    }

    public EventDatabase Database => _db;

    // ---------- Ciclo de vida ----------

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _db.Initialize();
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
        _inputs.ConfigurationReloaded += OnConfigurationReloaded;
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _sampleLoop = Task.Run(() => SampleLoopAsync(token), CancellationToken.None);
        _tickLoop = Task.Run(() => TickLoopAsync(token), CancellationToken.None);
        _dispatchLoop = Task.Run(() => _dispatcher.RunAsync(token), CancellationToken.None);
        LogStarted(_logger, _db.DatabasePath, _trackers.Count);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _inputs.ConfigurationReloaded -= OnConfigurationReloaded;
        if (_stop is not null)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        foreach (var task in new[] { _sampleLoop, _tickLoop, _dispatchLoop })
        {
            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Encerramento normal.
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stop?.Dispose();
        _reloadGate.Dispose();
    }

    /// <summary>Contrato do motor: só enfileira. Fila cheia descarta a amostra mais antiga (contada no resumo).</summary>
    public void OnSample(in AcquiredSample sample)
    {
        if (_samples.Reader.Count >= 20_000)
        {
            Interlocked.Increment(ref _dropped);
        }

        _samples.Writer.TryWrite(sample);
    }

    private async Task SampleLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _samples.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                ProcessPendingSamples();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Encerramento.
        }
    }

    private async Task TickLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.TickInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _lastError = ex.Message;
                    LogTickFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Encerramento.
        }
    }

    private async void OnConfigurationReloaded(object? sender, EventArgs e)
    {
        try
        {
            await ReloadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            LogReloadFailed(_logger, ex);
        }
    }

    // ---------- Cadastro ----------

    /// <summary>Relê alarmes, grupos, variáveis e dispositivos. Alarmes que continuam no cadastro mantêm o estado.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var definitions = await _alarms.ListAsync(ct).ConfigureAwait(false);
            var groups = await _groups.ListAsync(ct).ConfigureAwait(false);
            var variables = await _variables.ListAsync(ct).ConfigureAwait(false);
            var devices = await _devices.ListAsync(ct).ConfigureAwait(false);
            var stored = _restored ? [] : _db.LoadActive();
            var now = _clock.GetUtcNow();
            lock (_gate)
            {
                _variableMap = variables.ToDictionary(v => v.Id);
                _deviceMap = devices.ToDictionary(d => d.Id);
                _groupMap = groups.ToDictionary(g => g.Id);
                var next = new Dictionary<Guid, AlarmTracker>();
                foreach (var definition in definitions.Where(d => d.Enabled))
                {
                    if (_trackers.TryGetValue(definition.Id, out var existing))
                    {
                        existing.Redefine(definition);
                        next[definition.Id] = existing;
                    }
                    else
                    {
                        next[definition.Id] = new AlarmTracker(definition);
                    }
                }

                foreach (var s in stored)
                {
                    if (next.TryGetValue(s.AlarmId, out var tracker))
                    {
                        tracker.Restore(s.State, s.ActivatedAt, s.Value, s.NormalizedAt, s.AcknowledgedAt, s.AcknowledgedBy);
                    }
                }

                // Alarme na lista que saiu do cadastro (excluído ou desativado): fecha com um evento, nunca some calado.
                using var c = _db.Open();
                using var tx = c.BeginTransaction();
                foreach (var gone in _trackers.Values.Where(t => !next.ContainsKey(t.Definition.Id) && t.State is not null))
                {
                    WriteEvent(c, tx, gone, new AlarmTransition(AlarmEventType.Normalized, now, gone.LastValue, gone.ActivatedAt is { } at ? now - at : null), "Alarme desativado ou excluído do cadastro.");
                    EventDatabase.RemoveActive(c, tx, gone.Definition.Id);
                }

                foreach (var s in stored.Where(s => !next.ContainsKey(s.AlarmId)))
                {
                    EventDatabase.RemoveActive(c, tx, s.AlarmId);
                }

                tx.Commit();
                _trackers = next;
                _byVariable = next.Values
                    .Where(t => t.Definition.VariableId is not null && t.Definition.Kind != AlarmKind.Stale)
                    .GroupBy(t => t.Definition.VariableId!.Value)
                    .ToDictionary(g => g.Key, g => g.ToList());
                _restored = true;
            }
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    // ---------- Avaliação ----------

    /// <summary>Processa as amostras na fila (o laço chama; os testes também, para avançar de forma determinística).</summary>
    public void ProcessPendingSamples()
    {
        lock (_gate)
        {
            SqliteConnection? c = null;
            try
            {
                while (_samples.Reader.TryRead(out var sample))
                {
                    var value = sample.Quality == DataQuality.Good ? sample.Value.AsDouble() : null;
                    if (sample.Quality == DataQuality.Good)
                    {
                        _lastGood[sample.VariableId] = sample.Timestamp;
                    }

                    if (!_byVariable.TryGetValue(sample.VariableId, out var trackers))
                    {
                        continue;
                    }

                    var now = _clock.GetUtcNow();
                    foreach (var t in trackers)
                    {
                        var condition = AlarmCondition.ForValue(t.Definition, value, t.IsActive);
                        _lastCondition[t.Definition.Id] = condition;
                        if (t.Update(condition, value, now) is { } transition)
                        {
                            c ??= _db.Open();
                            Apply(c, t, transition, null);
                        }
                    }
                }
            }
            finally
            {
                c?.Dispose();
            }
        }
    }

    /// <summary>Avaliação por tempo: atrasos vencidos, variável sem atualização, comunicação, sistema e repetição.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        ProcessPendingSamples();
        var now = _clock.GetUtcNow();
        var running = _inputs.State == AcquisitionState.Running;
        _runningSince = running ? _runningSince ?? now : null;
        var checkSystem = _ticks++ % Math.Max(1, _options.SystemCheckEveryTicks) == 0;
        SystemReadings? system = null;
        if (checkSystem && _trackers.Values.Any(t => AlarmDefinition.IsSystem(t.Definition.Kind)))
        {
            try
            {
                system = await _systemReadings(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Sem leitura do sistema: alarmes de sistema mantêm o estado (nada é inventado).
                _lastError = "Leitura do estado do sistema: " + ex.Message;
            }
        }

        var devices = _inputs.GetDeviceStatuses().ToDictionary(d => d.DeviceId);
        lock (_gate)
        {
            using var c = _db.Open();
            foreach (var t in _trackers.Values)
            {
                var d = t.Definition;
                bool? condition;
                double? value = null;
                string? source = null;
                switch (d.Kind)
                {
                    case AlarmKind.Stale:
                        if (!running || d.VariableId is not { } vid)
                        {
                            condition = null;
                            break;
                        }

                        var since = _lastGood.TryGetValue(vid, out var good) && good > _runningSince!.Value ? good : _runningSince!.Value;
                        value = Math.Round((now - since).TotalSeconds, 1);
                        condition = AlarmCondition.ForValue(d, value, t.IsActive);
                        break;
                    case AlarmKind.CommunicationLoss:
                        condition = !running || d.DeviceId is not { } did ? null
                            : devices.TryGetValue(did, out var status) ? status.State is DeviceConnectionState.Disconnected or DeviceConnectionState.Reconnecting or DeviceConnectionState.Faulted
                            : null;
                        source = d.DeviceId is { } id && devices.TryGetValue(id, out var st) ? st.LastError : null;
                        break;
                    case AlarmKind.DatabaseFailure or AlarmKind.BufferNearLimit or AlarmKind.LowDiskSpace or AlarmKind.MqttFailure:
                        if (system is null)
                        {
                            continue;
                        }

                        (condition, value, source) = EvaluateSystem(t, system);
                        break;
                    default:
                        condition = _lastCondition.GetValueOrDefault(d.Id);
                        break;
                }

                if (source is not null || d.Kind is AlarmKind.DatabaseFailure or AlarmKind.MqttFailure)
                {
                    _lastSource[d.Id] = source;
                }

                if (t.Update(condition, value, now) is { } transition)
                {
                    Apply(c, t, transition, null);
                }

                // Repetição: alarme ativo sem reconhecimento reenviado a cada N minutos.
                if (d.RepeatMinutes > 0 && t.State == AlarmState.ActiveUnacknowledged && t.LastNotificationAt is { } last && now - last >= TimeSpan.FromMinutes(d.RepeatMinutes))
                {
                    Notify(c, null, t, new AlarmTransition(AlarmEventType.Activated, now, t.LastValue, null), repeat: true);
                }
            }
        }

        if (now - _lastRetention > TimeSpan.FromHours(1))
        {
            _lastRetention = now;
            var deleted = _db.DeleteEventsOlderThan(now.AddDays(-_options.EventRetentionDays));
            if (deleted > 0)
            {
                LogRetention(_logger, deleted, _options.EventRetentionDays);
            }
        }
    }

    private static (bool? Condition, double? Value, string? Source) EvaluateSystem(AlarmTracker t, SystemReadings system)
    {
        var d = t.Definition;
        switch (d.Kind)
        {
            case AlarmKind.DatabaseFailure when system.Storage is { } storage:
            {
                var targets = storage.Destinations.Where(x => x.Enabled && (d.TargetId is null || x.DatabaseId == d.TargetId)).ToList();
                var failing = targets.Where(x => !x.Available).Select(x => x.Name + (x.LastError is null ? string.Empty : $" ({x.LastError})")).ToList();
                if (d.TargetId is null && storage.Local.BlockedReason is { } blocked)
                {
                    failing.Add("Histórico local: " + blocked);
                }

                return (failing.Count > 0, null, failing.Count > 0 ? string.Join("; ", failing) : null);
            }

            case AlarmKind.BufferNearLimit when system.Storage is { } storage:
            {
                var worst = storage.Destinations
                    .Where(x => x.Enabled && x.BufferCapacity > 0 && (d.TargetId is null || x.DatabaseId == d.TargetId))
                    .Select(x => (x.Name, Percent: 100.0 * x.Pending / x.BufferCapacity))
                    .OrderByDescending(x => x.Percent)
                    .FirstOrDefault();
                return worst.Name is null ? (false, 0, null) : (AlarmCondition.ForValue(d, Math.Round(worst.Percent, 1), t.IsActive), Math.Round(worst.Percent, 1), worst.Name);
            }

            case AlarmKind.LowDiskSpace when system.Storage is { } storage:
            {
                var freeMb = Math.Round(storage.Local.FreeDiskBytes / 1024.0 / 1024.0, 0);
                return (AlarmCondition.ForValue(d, freeMb, t.IsActive), freeMb, storage.Local.DatabasePath);
            }

            case AlarmKind.MqttFailure when system.Mqtt is { } mqtt:
            {
                var failing = mqtt.Where(x => (d.TargetId is null || x.ConnectionId == d.TargetId) && !x.Connected)
                    .Select(x => x.Name + (x.LastError is null ? string.Empty : $" ({x.LastError})")).ToList();
                return (failing.Count > 0, null, failing.Count > 0 ? string.Join("; ", failing) : null);
            }

            default:
                return (null, null, null);
        }
    }

    // ---------- Transições, eventos e notificações ----------

    private void Apply(SqliteConnection c, AlarmTracker t, AlarmTransition transition, string? note)
    {
        using var tx = c.BeginTransaction();
        WriteEvent(c, tx, t, transition, note);
        EventDatabase.SaveActive(c, tx, t);
        if ((transition.Type == AlarmEventType.Activated && t.Definition.NotifyOnActivation)
            || (transition.Type == AlarmEventType.Normalized && t.Definition.NotifyOnNormalization))
        {
            Notify(c, tx, t, transition, repeat: false);
        }

        tx.Commit();
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var name = t.Definition.Name;
        switch (transition.Type)
        {
            case AlarmEventType.Activated:
                var priority = AlarmDefinition.PriorityName(t.Definition.Priority);
                var value = FormatValue(t, transition.Value);
                LogActivated(_logger, name, priority, value);
                break;
            case AlarmEventType.Normalized:
                var duration = FormatDuration(transition.Duration);
                LogNormalized(_logger, name, duration);
                break;
            default:
                LogAcknowledged(_logger, name, transition.User ?? "?");
                break;
        }
    }

    private void WriteEvent(SqliteConnection c, SqliteTransaction tx, AlarmTracker t, AlarmTransition transition, string? note)
    {
        var d = t.Definition;
        var fields = Fields(t, transition);
        var message = note ?? (string.IsNullOrWhiteSpace(d.Message) ? null : MessageTemplate.Render(d.Message, fields));
        if (transition.Comment is { Length: > 0 } comment)
        {
            message = message is null ? "Comentário: " + comment : message + " · Comentário: " + comment;
        }

        EventDatabase.AddEvent(c, tx, new AlarmEventRecord(
            0, d.Id, d.Name, d.Kind, d.Priority, transition.Type, transition.At, SourceOf(t), FormatValue(t, transition.Value),
            AlarmDefinition.UsesLimit(d.Kind) ? d.DescribeCondition(UnitOf(d)) : d.DescribeCondition(),
            transition.User, transition.Duration is { } duration ? (long)duration.TotalMilliseconds : null, message));
    }

    private void Notify(SqliteConnection c, SqliteTransaction? tx, AlarmTracker t, AlarmTransition transition, bool repeat)
    {
        var d = t.Definition;
        if (d.NotificationGroupId is not { } groupId)
        {
            return;
        }

        if (!_groupMap.TryGetValue(groupId, out var group) || !group.Enabled || group.Recipients.Count == 0)
        {
            LogGroupUnavailable(_logger, d.Name);
            return;
        }

        var now = transition.At;
        if (!repeat && t.LastNotificationAt is { } last && now - last < TimeSpan.FromMinutes(d.MinNotificationIntervalMinutes))
        {
            // Anti-repetição: o evento fica no histórico; só o e-mail é segurado.
            LogNotificationThrottled(_logger, d.Name, d.MinNotificationIntervalMinutes);
            return;
        }

        var fields = Fields(t, transition);
        var subject = string.IsNullOrWhiteSpace(d.Subject)
            ? $"[{fields["Priority"]}] {d.Name} – {fields["State"]}"
            : MessageTemplate.Render(d.Subject, fields);
        if (repeat)
        {
            subject = "(repetição) " + subject;
        }

        var details = string.Join(
            Environment.NewLine,
            $"Alarme: {d.Name}",
            $"Estado: {fields["State"]}",
            $"Equipamento: {fields["DeviceName"]}",
            $"Variável: {fields["VariableName"]}",
            $"Valor atual: {fields["Value"]}",
            $"Condição: {fields["Condition"]}",
            $"Prioridade: {fields["Priority"]}",
            $"Data e hora: {fields["Timestamp"]}");
        var body = string.IsNullOrWhiteSpace(d.Message)
            ? details
            : MessageTemplate.Render(d.Message, fields) + Environment.NewLine + Environment.NewLine + details;
        body += Environment.NewLine + Environment.NewLine + "— CodeControl DataHub (" + Environment.MachineName + ")";
        EventDatabase.Enqueue(c, tx, EmailChannel.ChannelName, string.Join(", ", group.Recipients), MessageTemplate.SingleLine(subject), body, now);
        t.LastNotificationAt = now;
        _dispatcher.Wake();
    }

    private Dictionary<string, string?> Fields(AlarmTracker t, AlarmTransition transition)
    {
        var d = t.Definition;
        var variable = d.VariableId is { } vid ? _variableMap.GetValueOrDefault(vid) : null;
        var deviceId = variable?.DeviceId ?? d.DeviceId;
        var device = deviceId is { } did ? _deviceMap.GetValueOrDefault(did) : null;
        return new Dictionary<string, string?>
        {
            ["DeviceName"] = device?.Name ?? (AlarmDefinition.IsSystem(d.Kind) ? "Sistema" : "—"),
            ["VariableName"] = variable?.Name ?? "—",
            ["Value"] = FormatValue(t, transition.Value) ?? "—",
            ["Unit"] = UnitOf(d) ?? string.Empty,
            ["Timestamp"] = transition.At.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", PtBr),
            ["AlarmName"] = d.Name,
            ["Priority"] = AlarmDefinition.PriorityName(d.Priority),
            ["Limit"] = d.Limit?.ToString("0.###", PtBr) ?? "—",
            ["Condition"] = d.DescribeCondition(UnitOf(d)),
            ["State"] = transition.Type switch
            {
                AlarmEventType.Activated => "Ativado",
                AlarmEventType.Normalized => "Normalizado",
                _ => "Reconhecido",
            },
        };
    }

    private string? UnitOf(AlarmDefinition d) => d.Kind switch
    {
        AlarmKind.Stale => "s",
        AlarmKind.LowDiskSpace => "MB",
        AlarmKind.BufferNearLimit => "%",
        _ => d.VariableId is { } vid ? _variableMap.GetValueOrDefault(vid)?.Unit : null,
    };

    private string SourceOf(AlarmTracker t)
    {
        var d = t.Definition;
        if (d.VariableId is { } vid && _variableMap.TryGetValue(vid, out var v))
        {
            return $"{_deviceMap.GetValueOrDefault(v.DeviceId)?.Name ?? "—"} · {v.Name}";
        }

        if (d.DeviceId is { } did && _deviceMap.TryGetValue(did, out var device))
        {
            return device.Name;
        }

        return _lastSource.GetValueOrDefault(d.Id) is { Length: > 0 } source ? "Sistema · " + source : "Sistema";
    }

    private string? FormatValue(AlarmTracker t, double? value)
    {
        if (value is not { } v)
        {
            return null;
        }

        var d = t.Definition;
        if (d.Kind == AlarmKind.DigitalState || (d.VariableId is { } vid && _variableMap.GetValueOrDefault(vid)?.DataType == DataType.Boolean))
        {
            return v != 0 ? "Ligado" : "Desligado";
        }

        var decimals = d.VariableId is { } id && _variableMap.TryGetValue(id, out var variable) ? variable.Decimals : 1;
        var unit = UnitOf(d);
        return v.ToString("N" + Math.Clamp(decimals, 0, 6), PtBr) + (string.IsNullOrEmpty(unit) ? string.Empty : " " + unit);
    }

    private static string FormatDuration(TimeSpan? duration) => duration is not { } d ? "—"
        : d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min"
        : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds} s"
        : $"{d.TotalSeconds:0} s";

    // ---------- IAlarmRuntime ----------

    public Task<AlarmSummary> GetSummaryAsync(CancellationToken ct = default)
    {
        int configured, active, unacked;
        AlarmPriority? highest;
        lock (_gate)
        {
            configured = _trackers.Count;
            var listed = _trackers.Values.Where(t => t.State is not null).ToList();
            active = listed.Count(t => t.IsActive);
            var pending = listed.Where(t => t.State is AlarmState.ActiveUnacknowledged or AlarmState.NormalUnacknowledged && t.Definition.RequiresAcknowledgement).ToList();
            unacked = pending.Count;
            highest = pending.Count == 0 ? null : pending.Max(t => t.Definition.Priority);
        }

        var (pendingNotifications, failed) = _db.CountNotifications();
        return Task.FromResult(new AlarmSummary(
            _sampleLoop is not null, configured, configured, active, unacked, highest, pendingNotifications, failed, _db.CountEvents(),
            Interlocked.Read(ref _dropped), _lastError ?? _dispatcher.LastError));
    }

    public Task<IReadOnlyList<ActiveAlarm>> GetActiveAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<ActiveAlarm> list = [.. _trackers.Values
                .Where(t => t.State is not null && t.ActivatedAt is not null)
                .OrderByDescending(t => t.State == AlarmState.ActiveUnacknowledged)
                .ThenByDescending(t => t.Definition.Priority)
                .ThenByDescending(t => t.ActivatedAt)
                .Select(t => new ActiveAlarm(
                    t.Definition.Id, t.Definition.Name, t.Definition.Kind, t.Definition.Priority, t.State!.Value, t.Definition.RequiresAcknowledgement,
                    SourceOf(t), t.Definition.DescribeCondition(UnitOf(t.Definition)),
                    string.IsNullOrWhiteSpace(t.Definition.Message) ? null : MessageTemplate.Render(t.Definition.Message, Fields(t, new AlarmTransition(AlarmEventType.Activated, t.ActivatedAt!.Value, t.ValueAtActivation, null))),
                    t.ActivatedAt!.Value, FormatValue(t, t.ValueAtActivation), FormatValue(t, t.LastValue), t.NormalizedAt, t.AcknowledgedAt, t.AcknowledgedBy))];
            return Task.FromResult(list);
        }
    }

    public Task<AlarmOperationResult> AcknowledgeAsync(Guid? alarmId, string user, string? comment, CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var count = 0;
        lock (_gate)
        {
            var targets = alarmId is { } id
                ? _trackers.TryGetValue(id, out var one) ? [one] : []
                : _trackers.Values.Where(t => t.State is AlarmState.ActiveUnacknowledged or AlarmState.NormalUnacknowledged).ToList();
            if (targets.Count == 0)
            {
                return Task.FromResult(new AlarmOperationResult(false, alarmId is null ? "Não há alarmes aguardando reconhecimento." : "Alarme não encontrado na lista de ativos."));
            }

            using var c = _db.Open();
            foreach (var t in targets)
            {
                if (t.Acknowledge(user, string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(), now) is { } transition)
                {
                    Apply(c, t, transition, null);
                    count++;
                }
            }
        }

        return Task.FromResult(count == 0
            ? new AlarmOperationResult(false, "O alarme já estava reconhecido.")
            : new AlarmOperationResult(true, count == 1 ? "Alarme reconhecido." : $"{count} alarmes reconhecidos.", count));
    }

    public Task<AlarmEventPage> QueryEventsAsync(AlarmEventQuery query, CancellationToken ct = default) => Task.FromResult(_db.QueryEvents(query));

    public Task<IReadOnlyList<NotificationRecord>> GetNotificationsAsync(int max, CancellationToken ct = default) => Task.FromResult(_db.ListNotifications(max));

    public Task<AlarmOperationResult> SendTestEmailAsync(string recipient, string user, CancellationToken ct = default) => _dispatcher.SendTestAsync(recipient, user, ct);

    public Task<AlarmOperationResult> RetryFailedNotificationsAsync(string user, CancellationToken ct = default)
    {
        var count = _db.RequeueFailed(_clock.GetUtcNow());
        _dispatcher.Wake();
        LogRequeued(_logger, count, user);
        return Task.FromResult(new AlarmOperationResult(true, count == 0 ? "Nenhuma notificação com falha." : $"{count} notificação(ões) recolocada(s) na fila.", count));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Motor de alarmes iniciado ({Path}), {Count} alarme(s) habilitado(s).")]
    private static partial void LogStarted(ILogger logger, string path, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Alarme ATIVADO: {Name} (prioridade {Priority}, valor {Value}).")]
    private static partial void LogActivated(ILogger logger, string name, string priority, string? value);

    [LoggerMessage(Level = LogLevel.Information, Message = "Alarme normalizado: {Name} (duração {Duration}).")]
    private static partial void LogNormalized(ILogger logger, string name, string duration);

    [LoggerMessage(Level = LogLevel.Information, Message = "Alarme reconhecido: {Name} por {User}.")]
    private static partial void LogAcknowledged(ILogger logger, string name, string user);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Alarme '{Name}' tem grupo de notificação inexistente, desativado ou vazio: nada foi enviado.")]
    private static partial void LogGroupUnavailable(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notificação do alarme '{Name}' segurada: intervalo mínimo de {Minutes} min entre e-mails.")]
    private static partial void LogNotificationThrottled(ILogger logger, string name, int minutes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Limpeza do histórico de alarmes: {Count} registro(s) com mais de {Days} dias removidos.")]
    private static partial void LogRetention(ILogger logger, int count, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} notificação(ões) com falha recolocada(s) na fila por {User}.")]
    private static partial void LogRequeued(ILogger logger, int count, string user);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha na avaliação periódica dos alarmes.")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao recarregar o cadastro de alarmes.")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);
}
