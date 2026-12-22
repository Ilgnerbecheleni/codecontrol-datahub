using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.Logging;

namespace CodeControl.Runtime.Engine;

/// <summary>
/// Motor de aquisição: um <see cref="DeviceWorker"/> por dispositivo habilitado, uma fila limitada
/// (<see cref="Channel{T}"/>) e um processador único que atualiza o cache de últimos valores.
/// Não depende de WPF: roda igual dentro da interface (etapa 1) ou no Windows Service (etapa 2).
/// </summary>
public sealed partial class AcquisitionEngine : IRuntimeClient, IAsyncDisposable
{
    private static readonly JsonSerializerOptions FingerprintJson = new() { WriteIndented = false };

    private readonly IDeviceRepository _devices;
    private readonly IVariableRepository _variables;
    private readonly IProtocolDriverRegistry _drivers;
    private readonly TimeProvider _clock;
    private readonly RuntimeOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly Core.Licensing.ILicenseProvider? _licenses;
    private string? _lastLicenseNote;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, CacheEntry> _cache = new();
    private readonly Dictionary<Guid, DeviceWorker> _workers = [];
    private readonly IAcquisitionSampleSink[] _sinks;

    private volatile ConfigurationView _config = ConfigurationView.Empty;
    private Channel<AcquiredSample>? _channel;
    private Task? _processor;
    private volatile AcquisitionState _state = AcquisitionState.Stopped;
    private volatile bool _paused;
    private DateTimeOffset? _startedAt;
    private long _totalReads;
    private long _totalErrors;
    private long _dropped;
    private int _disposed;
    private RateSample _rate;
    private readonly DateTimeOffset _processStartedAt = DateTimeOffset.UtcNow;

    public AcquisitionEngine(
        IDeviceRepository devices,
        IVariableRepository variables,
        IProtocolDriverRegistry drivers,
        TimeProvider clock,
        RuntimeOptions options,
        ILoggerFactory loggerFactory,
        IEnumerable<IAcquisitionSampleSink>? sinks = null,
        Core.Licensing.ILicenseProvider? licenses = null)
    {
        _licenses = licenses;
        _sinks = sinks?.ToArray() ?? [];
        _devices = devices;
        _variables = variables;
        _drivers = drivers;
        _clock = clock;
        _options = options;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<AcquisitionEngine>();
        _rate = new RateSample(clock.GetUtcNow(), 0, 0);
    }

    public event EventHandler<AcquisitionStateChangedEventArgs>? StateChanged;

    /// <summary>Disparado depois de cada recarga do cadastro (módulos como o MQTT releem a sua configuração).</summary>
    public event EventHandler? ConfigurationReloaded;

    public AcquisitionState State => _state;

    public string HostDescription => _options.HostDescription;

    public RuntimeHostKind HostKind => _options.HostKind;

    /// <summary>No próprio processo a "conexão" é direta; o servidor de pipe tem a sua própria visão.</summary>
    public RuntimeConnectionInfo GetConnectionInfo() =>
        new(_options.HostKind, true, "processo local", typeof(AcquisitionEngine).Assembly.GetName().Version?.ToString(),
            Environment.ProcessId, _processStartedAt, null, 0, null);

    public async Task<ConnectionTestResult> TestConnectionAsync(Guid deviceId, CancellationToken ct = default)
    {
        var device = await _devices.GetAsync(deviceId, ct).ConfigureAwait(false);
        if (device is null)
        {
            return new ConnectionTestResult(false, "Dispositivo não encontrado.", null, 0, 0);
        }

        var variables = await _variables.ListByDeviceAsync(deviceId, ct).ConfigureAwait(false);
        return await new ConnectionTester(_drivers).TestAsync(device, variables, ct).ConfigureAwait(false);
    }

    public async Task<WriteValueResult> WriteValueAsync(Guid variableId, VariableValue value, string user, CancellationToken ct = default)
    {
        // Sempre relê o cadastro: a interface pode estar desatualizada, e a regra vale no motor.
        var variable = await _variables.GetAsync(variableId, ct).ConfigureAwait(false);
        if (variable is null)
        {
            return new WriteValueResult(false, "Variável não encontrada.");
        }

        if (!variable.AllowWrite)
        {
            return new WriteValueResult(false, $"A variável '{variable.Name}' é somente leitura. Libere a escrita no cadastro da variável.");
        }

        if (!variable.Enabled)
        {
            return new WriteValueResult(false, $"A variável '{variable.Name}' está desabilitada.");
        }

        var (raw, error) = ValueConverter.ToRaw(variable, value);
        if (error is not null)
        {
            return new WriteValueResult(false, error);
        }

        DeviceWorker? worker;
        lock (_workers)
        {
            _workers.TryGetValue(variable.DeviceId, out worker);
        }

        if (worker is null || _state != AcquisitionState.Running)
        {
            return new WriteValueResult(false, "A aquisição precisa estar em execução e o dispositivo conectado para escrever.");
        }

        try
        {
            await worker.WriteAsync(variable, raw, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogWriteFailed(_logger, ex, variable.Name, user);
            return new WriteValueResult(false, $"Falha na escrita: {ex.Message}");
        }

        LogWritten(_logger, variable.Name, value.ToString(), raw.ToString(), user);
        return new WriteValueResult(true, $"Valor {value.Format(variable.Decimals)} gravado em '{variable.Name}'.");
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state == AcquisitionState.Paused)
            {
                _paused = false;
                SetState(AcquisitionState.Running);
                LogResumed(_logger);
                return;
            }

            if (_state != AcquisitionState.Stopped)
            {
                return;
            }

            SetState(AcquisitionState.Starting);
            _channel = Channel.CreateBounded<AcquiredSample>(
                new BoundedChannelOptions(_options.SampleQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                },
                _ => Interlocked.Increment(ref _dropped));
            _processor = Task.Run(() => ProcessAsync(_channel.Reader), CancellationToken.None);
            _paused = false;
            _startedAt = _clock.GetUtcNow();

            await ApplyConfigurationAsync(ct).ConfigureAwait(false);
            SetState(AcquisitionState.Running);
            LogStarted(_logger, _workers.Count);
        }
        catch
        {
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PauseAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state == AcquisitionState.Running)
            {
                _paused = true;
                SetState(AcquisitionState.Paused);
                LogPaused(_logger);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state is AcquisitionState.Running or AcquisitionState.Paused)
            {
                await StopCoreAsync().ConfigureAwait(false);
                LogStopped(_logger);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Relê o cadastro. Sempre atualiza a visão usada nos snapshots; com a aquisição ativa, reinicia
    /// apenas os workers cujo dispositivo (ou variáveis) mudou.
    /// </summary>
    public async Task ReloadConfigurationAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state is AcquisitionState.Running or AcquisitionState.Paused)
            {
                await ApplyConfigurationAsync(ct).ConfigureAwait(false);
            }
            else
            {
                _config = await LoadConfigurationAsync(ct).ConfigureAwait(false);
                PruneCache();
            }
        }
        finally
        {
            _gate.Release();
        }

        ConfigurationReloaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Cadastro carregado no motor (variáveis com o dispositivo), usado pelas variáveis calculadas.</summary>
    public IReadOnlyList<(Variable Variable, Device Device)> ConfiguredVariables => _config.Variables;

    public IReadOnlyList<VariableSnapshot> GetVariableSnapshots()
    {
        var config = _config;
        var now = _clock.GetUtcNow();
        var running = _state is AcquisitionState.Running or AcquisitionState.Paused;
        var list = new List<VariableSnapshot>(config.Variables.Count);
        foreach (var (variable, device) in config.Variables)
        {
            _cache.TryGetValue(variable.Id, out var entry);
            var quality = ComputeQuality(variable, device, entry, running, now);
            list.Add(new VariableSnapshot(
                variable.Id,
                device.Id,
                entry?.Value ?? VariableValue.None,
                entry?.Raw,
                quality,
                entry?.Timestamp,
                entry?.ReadCount ?? 0,
                entry?.ErrorCount ?? 0));
        }

        return list;
    }

    public IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses()
    {
        var config = _config;
        var result = new List<DeviceRuntimeStatus>(config.Devices.Count);
        foreach (var device in config.Devices)
        {
            DeviceWorker? worker;
            lock (_workers)
            {
                _workers.TryGetValue(device.Id, out worker);
            }

            if (worker is not null)
            {
                result.Add(worker.GetStatus());
            }
            else
            {
                var state = !device.Enabled ? DeviceConnectionState.Disabled : DeviceConnectionState.Disconnected;
                result.Add(new DeviceRuntimeStatus(device.Id, device.Name, device.Protocol, state, null, null, 0, 0, null, null, DeviceEndpoint.Describe(device)));
            }
        }

        return result;
    }

    public RuntimeStatistics GetStatistics()
    {
        var now = _clock.GetUtcNow();
        var reads = Interlocked.Read(ref _totalReads);
        var errors = Interlocked.Read(ref _totalErrors);
        var previous = _rate;
        var elapsed = (now - previous.At).TotalSeconds;
        var rate = previous.Rate;
        if (elapsed >= 1)
        {
            rate = _state == AcquisitionState.Running ? (reads + errors - previous.Count) / elapsed : 0;
            _rate = new RateSample(now, reads + errors, rate);
        }

        var channel = _channel;
        int workers;
        lock (_workers)
        {
            workers = _workers.Count;
        }

        return new RuntimeStatistics(
            _state,
            _startedAt,
            Math.Max(0, rate),
            reads,
            errors,
            channel?.Reader.CanCount == true ? channel.Reader.Count : 0,
            _options.SampleQueueCapacity,
            Interlocked.Read(ref _dropped),
            workers);
    }

    /// <summary>Idempotente: o contêiner de DI pode descartar a mesma instância por mais de um registro.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private static DataQuality ComputeQuality(Variable variable, Device device, CacheEntry? entry, bool running, DateTimeOffset now)
    {
        if (!device.Enabled || !variable.Enabled)
        {
            return DataQuality.Disabled;
        }

        if (!running)
        {
            return entry is null ? DataQuality.Waiting : DataQuality.Disconnected;
        }

        if (entry is null)
        {
            return DataQuality.Waiting;
        }

        if (entry.Quality == DataQuality.Good &&
            (now - entry.Timestamp).TotalMilliseconds > variable.EffectiveStaleTimeoutMs(device.PollingIntervalMs))
        {
            return DataQuality.Stale;
        }

        return entry.Quality;
    }

    private async Task ApplyConfigurationAsync(CancellationToken ct)
    {
        var config = await LoadConfigurationAsync(ct).ConfigureAwait(false);
        var desired = config.Devices
            .Where(d => d.Enabled)
            .ToDictionary(d => d.Id, d => (Device: d, Variables: config.VariablesByDevice.GetValueOrDefault(d.Id) ?? []));

        List<DeviceWorker> toStop;
        lock (_workers)
        {
            toStop = _workers.Values
                .Where(w => !desired.TryGetValue(w.DeviceId, out var d) || Fingerprint(d.Device, d.Variables) != w.Fingerprint)
                .ToList();
            foreach (var worker in toStop)
            {
                _workers.Remove(worker.DeviceId);
            }
        }

        foreach (var worker in toStop)
        {
            await worker.DisposeAsync().ConfigureAwait(false);
        }

        _config = config;
        PruneCache();

        foreach (var (id, (device, variables)) in desired)
        {
            lock (_workers)
            {
                if (_workers.ContainsKey(id))
                {
                    continue;
                }
            }

            var worker = new DeviceWorker(
                device,
                variables,
                Fingerprint(device, variables),
                _drivers,
                _channel!.Writer,
                () => _paused,
                _clock,
                _options,
                _loggerFactory.CreateLogger<DeviceWorker>());
            lock (_workers)
            {
                _workers[id] = worker;
            }

            worker.Start();
        }
    }

    private async Task<ConfigurationView> LoadConfigurationAsync(CancellationToken ct)
    {
        var devices = await _devices.ListAsync(ct).ConfigureAwait(false);
        var variables = await _variables.ListAsync(ct).ConfigureAwait(false);
        await ApplyLicenseLimitsAsync(devices, variables, ct).ConfigureAwait(false);
        return ConfigurationView.Create(devices, variables);
    }

    /// <summary>
    /// Limites da licença (seção 30): o que passar do limite fica desabilitado só no motor (o cadastro não muda),
    /// mantendo os mais antigos. Falha ao consultar a licença nunca para a aquisição.
    /// </summary>
    private async Task ApplyLicenseLimitsAsync(IReadOnlyList<Device> devices, IReadOnlyList<Variable> variables, CancellationToken ct)
    {
        if (_licenses is null)
        {
            return;
        }

        Core.Licensing.LicenseLimits limits;
        try
        {
            limits = (await _licenses.GetStatusAsync(ct).ConfigureAwait(false)).Limits;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            LogLicenseUnavailable(_logger, ex.Message);
            return;
        }

        var notes = new List<string>();
        if (!limits.Has(Core.Licensing.LicenseFeature.CalculatedVariables))
        {
            foreach (var d in devices.Where(d => d.Enabled && d.Protocol == ProtocolType.Calculated))
            {
                d.Enabled = false;
                notes.Add($"dispositivo de cálculo '{d.Name}' (variáveis calculadas não fazem parte da edição)");
            }
        }

        if (limits.MaxDevices is { } maxDevices)
        {
            foreach (var d in devices.Where(d => d.Enabled).OrderBy(d => d.CreatedAt).Skip(maxDevices))
            {
                d.Enabled = false;
                notes.Add($"dispositivo '{d.Name}'");
            }
        }

        var enabledDevices = devices.Where(d => d.Enabled).Select(d => d.Id).ToHashSet();
        if (limits.MaxVariables is { } maxVariables)
        {
            var over = variables.Where(v => v.Enabled && enabledDevices.Contains(v.DeviceId)).OrderBy(v => v.CreatedAt).Skip(maxVariables).ToList();
            foreach (var v in over)
            {
                v.Enabled = false;
            }

            if (over.Count > 0)
            {
                notes.Add($"{over.Count} variável(is) além de {maxVariables}");
            }
        }

        var note = notes.Count == 0 ? null : string.Join("; ", notes);
        if (note is not null && note != _lastLicenseNote)
        {
            LogLicenseLimited(_logger, note);
        }

        _lastLicenseNote = note;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Limite da licença: fora da aquisição (o cadastro e o histórico continuam): {Items}.")]
    private static partial void LogLicenseLimited(ILogger logger, string items);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Não foi possível consultar a licença; a aquisição segue sem limites: {Error}")]
    private static partial void LogLicenseUnavailable(ILogger logger, string error);

    private void PruneCache()
    {
        var known = _config.Variables.Select(v => v.Variable.Id).ToHashSet();
        foreach (var id in _cache.Keys)
        {
            if (!known.Contains(id))
            {
                _cache.TryRemove(id, out _);
            }
        }
    }

    private async Task StopCoreAsync()
    {
        SetState(AcquisitionState.Stopping);
        List<DeviceWorker> workers;
        lock (_workers)
        {
            workers = [.. _workers.Values];
            _workers.Clear();
        }

        foreach (var worker in workers)
        {
            await worker.DisposeAsync().ConfigureAwait(false);
        }

        _channel?.Writer.TryComplete();
        if (_processor is not null)
        {
            await _processor.ConfigureAwait(false);
        }

        _channel = null;
        _processor = null;
        _paused = false;
        _startedAt = null;
        SetState(AcquisitionState.Stopped);
    }

    private async Task ProcessAsync(ChannelReader<AcquiredSample> reader)
    {
        await foreach (var sample in reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (sample.Quality == DataQuality.Good)
            {
                Interlocked.Increment(ref _totalReads);
            }
            else if (sample.Quality == DataQuality.Bad)
            {
                Interlocked.Increment(ref _totalErrors);
            }

            _cache.AddOrUpdate(
                sample.VariableId,
                _ => CacheEntry.From(sample),
                (_, existing) => existing.Update(sample));

            foreach (var sink in _sinks)
            {
                try
                {
                    sink.OnSample(in sample);
                }
                catch (Exception ex)
                {
                    // Contrato violado por um destino: registra e segue, a aquisição não para por causa dele.
                    LogSinkFailed(_logger, ex, sink.GetType().Name);
                }
            }
        }
    }

    private void SetState(AcquisitionState state)
    {
        _state = state;
        StateChanged?.Invoke(this, new AcquisitionStateChangedEventArgs(state));
    }

    /// <summary>
    /// Identifica o que a aquisição usa. Campos só de armazenamento ficam de fora: mudar a política de histórico
    /// não reinicia a comunicação com o equipamento.
    /// </summary>
    private static string Fingerprint(Device device, IReadOnlyList<Variable> variables) =>
        JsonSerializer.Serialize(
            new
            {
                device,
                variables = variables.Select(v => new
                {
                    v.Id, v.Name, v.DataType, v.Address, v.Decimals, v.AcquisitionIntervalMs, v.ScalingMode, v.Factor, v.Offset,
                    v.RawMin, v.RawMax, v.EngineeringMin, v.EngineeringMax, v.StaleTimeoutMs, v.Enabled, v.AllowWrite,
                    v.ProtocolSettingsJson, v.Simulation, v.MinValue, v.MaxValue,
                }),
            },
            FingerprintJson);

    [LoggerMessage(Level = LogLevel.Error, Message = "Destino de amostras {Sink} falhou ao receber uma amostra.")]
    private static partial void LogSinkFailed(ILogger logger, Exception exception, string sink);

    [LoggerMessage(Level = LogLevel.Information, Message = "Aquisição iniciada com {WorkerCount} dispositivo(s) habilitado(s).")]
    private static partial void LogStarted(ILogger logger, int workerCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Aquisição pausada.")]
    private static partial void LogPaused(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Aquisição retomada.")]
    private static partial void LogResumed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Aquisição parada.")]
    private static partial void LogStopped(ILogger logger);

    private readonly record struct RateSample(DateTimeOffset At, long Count, double Rate);

    /// <summary>Último valor conhecido. Uma leitura ruim atualiza a qualidade, mas preserva o último valor bom.</summary>
    private sealed record CacheEntry(VariableValue Value, double? Raw, DataQuality Quality, DateTimeOffset Timestamp, long ReadCount, long ErrorCount)
    {
        public static CacheEntry From(AcquiredSample s) => new(
            s.Value, s.Raw, s.Quality, s.Timestamp, s.Quality == DataQuality.Good ? 1 : 0, s.Quality == DataQuality.Bad ? 1 : 0);

        public CacheEntry Update(AcquiredSample s) => s.Quality == DataQuality.Good
            ? new CacheEntry(s.Value, s.Raw, s.Quality, s.Timestamp, ReadCount + 1, ErrorCount)
            : this with { Quality = s.Quality, Timestamp = s.Timestamp, ErrorCount = ErrorCount + (s.Quality == DataQuality.Bad ? 1 : 0) };
    }

    private sealed class ConfigurationView
    {
        public static readonly ConfigurationView Empty = new([], [], new Dictionary<Guid, IReadOnlyList<Variable>>());

        private ConfigurationView(
            IReadOnlyList<Device> devices,
            IReadOnlyList<(Variable Variable, Device Device)> variables,
            IReadOnlyDictionary<Guid, IReadOnlyList<Variable>> byDevice)
        {
            Devices = devices;
            Variables = variables;
            VariablesByDevice = byDevice;
        }

        public IReadOnlyList<Device> Devices { get; }

        public IReadOnlyList<(Variable Variable, Device Device)> Variables { get; }

        public IReadOnlyDictionary<Guid, IReadOnlyList<Variable>> VariablesByDevice { get; }

        public static ConfigurationView Create(IReadOnlyList<Device> devices, IReadOnlyList<Variable> variables)
        {
            var byId = devices.ToDictionary(d => d.Id);
            var pairs = variables.Where(v => byId.ContainsKey(v.DeviceId)).Select(v => (v, byId[v.DeviceId])).ToList();
            var byDevice = variables.GroupBy(v => v.DeviceId).ToDictionary(g => g.Key, g => (IReadOnlyList<Variable>)g.ToList());
            return new ConfigurationView(devices, pairs, byDevice);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Escrita em '{VariableName}' gravada: {Value} (bruto {Raw}) por {User}.")]
    private static partial void LogWritten(ILogger logger, string variableName, string value, string raw, string user);

    [LoggerMessage(Level = LogLevel.Error, Message = "Escrita em '{VariableName}' por {User} falhou.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception, string variableName, string user);
}
