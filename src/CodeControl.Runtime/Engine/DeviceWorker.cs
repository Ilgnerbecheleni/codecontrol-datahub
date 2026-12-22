using System.Diagnostics;
using System.Threading.Channels;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.Logging;

namespace CodeControl.Runtime.Engine;

/// <summary>
/// Executa a aquisição de UM dispositivo numa Task própria (não uma thread por variável).
/// Isolamento: qualquer exceção do driver fica aqui dentro; o dispositivo entra em reconexão
/// e os demais seguem normalmente.
/// </summary>
internal sealed partial class DeviceWorker : IAsyncDisposable
{
    private readonly Device _device;
    private readonly List<Variable> _variables;
    private readonly IProtocolDriverRegistry _registry;
    private readonly ChannelWriter<AcquiredSample> _writer;
    private readonly Func<bool> _isPaused;
    private readonly TimeProvider _clock;
    private readonly BackoffPolicy _backoff;
    private IProtocolDriver? _driver;
    private readonly ILogger _logger;
    private readonly Dictionary<Guid, DateTimeOffset> _nextDue = [];
    private CancellationTokenSource? _cts;
    private Task? _task;

    private volatile DeviceConnectionState _state = DeviceConnectionState.Disconnected;
    private long _totalReads;
    private long _totalErrors;
    private long _lastCommunicationTicks;
    private double _lastResponseMs = double.NaN;
    private string? _lastError;

    public DeviceWorker(
        Device device,
        IReadOnlyList<Variable> variables,
        string fingerprint,
        IProtocolDriverRegistry registry,
        ChannelWriter<AcquiredSample> writer,
        Func<bool> isPaused,
        TimeProvider clock,
        RuntimeOptions options,
        ILogger logger)
    {
        _device = device;
        _variables = variables.Where(v => v.Enabled).ToList();
        Fingerprint = fingerprint;
        _registry = registry;
        _writer = writer;
        _isPaused = isPaused;
        _clock = clock;
        _logger = logger;
        _backoff = new BackoffPolicy(TimeSpan.FromMilliseconds(device.ReconnectIntervalMs), options.MaxReconnectDelay > TimeSpan.FromMilliseconds(device.ReconnectIntervalMs)
            ? options.MaxReconnectDelay
            : TimeSpan.FromMilliseconds(device.ReconnectIntervalMs));
    }

    /// <summary>Resumo da configuração; se mudar, o motor reinicia este worker.</summary>
    public string Fingerprint { get; }

    public Guid DeviceId => _device.Id;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _task = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_cts is null || _task is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // encerramento normal
        }

        _state = DeviceConnectionState.Disconnected;
        PublishForAll(DataQuality.Disconnected, "Aquisição parada.");
    }

    public DeviceRuntimeStatus GetStatus()
    {
        var ticks = Interlocked.Read(ref _lastCommunicationTicks);
        var response = Volatile.Read(ref _lastResponseMs);
        return new DeviceRuntimeStatus(
            _device.Id,
            _device.Name,
            _device.Protocol,
            _state,
            ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero),
            double.IsNaN(response) ? null : response,
            Interlocked.Read(ref _totalReads),
            Interlocked.Read(ref _totalErrors),
            Volatile.Read(ref _lastError),
            (Volatile.Read(ref _driver) as ITrafficReporter)?.Traffic,
            DeviceEndpoint.Describe(_device));
    }

    /// <summary>Escrita pelo mesmo driver (e conexão) da aquisição; o driver serializa com as leituras.</summary>
    public async Task WriteAsync(Variable variable, VariableValue raw, CancellationToken ct)
    {
        var driver = Volatile.Read(ref _driver);
        if (driver is null || !driver.IsConnected || _state is not (DeviceConnectionState.Connected or DeviceConnectionState.WaitingData))
        {
            throw new InvalidOperationException($"O dispositivo '{_device.Name}' não está conectado.");
        }

        if (driver.HandlesRequestTimeouts)
        {
            await driver.WriteAsync(variable, raw, ct).ConfigureAwait(false);
        }
        else
        {
            await WithTimeout(c => driver.WriteAsync(variable, raw, c), ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        IProtocolDriver driver;
        try
        {
            driver = _registry.Create(_device);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.Text.Json.JsonException)
        {
            Fail(ex.Message);
            _state = DeviceConnectionState.Faulted;
            PublishForAll(DataQuality.Bad, ex.Message);
            LogDriverUnavailable(_logger, _device.Name, ex.Message);
            return;
        }

        Volatile.Write(ref _driver, driver);
        await using (driver.ConfigureAwait(false))
        {
            var attempt = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _state = attempt == 0 ? DeviceConnectionState.Connecting : DeviceConnectionState.Reconnecting;
                    await WithTimeout(driver.ConnectAsync, ct).ConfigureAwait(false);
                    if (attempt > 0)
                    {
                        LogReconnected(_logger, _device.Name, attempt);
                    }
                    else
                    {
                        LogConnected(_logger, _device.Name);
                    }

                    attempt = 0;
                    _state = DeviceConnectionState.WaitingData;
                    await PollAsync(driver, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Exceção do driver = perda de comunicação. Registrada (não ocultada) e tratada com reconexão.
                    attempt++;
                    Fail(ex.Message);
                    PublishForAll(DataQuality.Disconnected, ex.Message);
                    _state = attempt > _device.RetryCount ? DeviceConnectionState.Faulted : DeviceConnectionState.Reconnecting;
                    var delay = _backoff.GetDelay(attempt);
                    LogCommunicationFailure(_logger, ex, _device.Name, attempt, (int)delay.TotalMilliseconds);

                    try
                    {
                        await driver.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception disconnectError)
                    {
                        LogDisconnectFailure(_logger, disconnectError, _device.Name);
                    }

                    try
                    {
                        await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }

            try
            {
                await driver.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogDisconnectFailure(_logger, ex, _device.Name);
            }
        }
    }

    private async Task PollAsync(IProtocolDriver driver, CancellationToken ct)
    {
        if (_variables.Count == 0)
        {
            // Conectado, mas sem variáveis habilitadas: só aguarda.
            await Task.Delay(Timeout.InfiniteTimeSpan, _clock, ct).ConfigureAwait(false);
            return;
        }

        var tick = TimeSpan.FromMilliseconds(Math.Max(
            Device.MinPollingIntervalMs,
            _variables.Min(v => v.EffectiveIntervalMs(_device.PollingIntervalMs))));

        using var timer = new PeriodicTimer(tick, _clock);
        var due = new List<Variable>(_variables.Count);
        do
        {
            if (_isPaused())
            {
                continue;
            }

            // Agenda pelo horário previsto (não pelo da leitura) e aceita até meio tick de antecipação: o timer
            // dispara com alguns ms de variação, e sem isso uma variável de 500 ms era lida a cada ~800 ms
            // (achado no teste de carga). Se ficou para trás (ex.: dispositivo lento), recomeça a partir de agora.
            var now = _clock.GetUtcNow();
            var tolerance = tick / 2;
            due.Clear();
            foreach (var variable in _variables)
            {
                var interval = TimeSpan.FromMilliseconds(variable.EffectiveIntervalMs(_device.PollingIntervalMs));
                if (!_nextDue.TryGetValue(variable.Id, out var next) || next - tolerance <= now)
                {
                    due.Add(variable);
                    var following = _nextDue.ContainsKey(variable.Id) ? next + interval : now + interval;
                    _nextDue[variable.Id] = following <= now ? now + interval : following;
                }
            }

            if (due.Count == 0)
            {
                continue;
            }

            var stopwatch = Stopwatch.StartNew();
            var results = driver.HandlesRequestTimeouts
                ? await driver.ReadAsync(due, ct).ConfigureAwait(false)
                : await WithTimeout(c => driver.ReadAsync(due, c), ct).ConfigureAwait(false);
            stopwatch.Stop();

            if (driver.ReportsOnlyChanges)
            {
                // Orientado a eventos: "comunicação" = chegada de mensagem; sem mensagem nova, nada a publicar.
                if (results.Count == 0)
                {
                    continue;
                }

                Interlocked.Exchange(ref _lastCommunicationTicks, _clock.GetUtcNow().UtcTicks);
                Publish(due, results, onlyReturned: true);
                _state = DeviceConnectionState.Connected;
                continue;
            }

            Volatile.Write(ref _lastResponseMs, stopwatch.Elapsed.TotalMilliseconds);
            Interlocked.Exchange(ref _lastCommunicationTicks, _clock.GetUtcNow().UtcTicks);
            Publish(due, results);
            _state = DeviceConnectionState.Connected;
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void Publish(List<Variable> requested, IReadOnlyList<DriverReadResult> results, bool onlyReturned = false)
    {
        var byId = results.ToDictionary(r => r.VariableId);
        foreach (var variable in requested)
        {
            if (onlyReturned && !byId.ContainsKey(variable.Id))
            {
                continue;
            }

            var result = byId.TryGetValue(variable.Id, out var r)
                ? r
                : DriverReadResult.Failed(variable.Id, "O driver não retornou valor para a variável.");
            var converted = ValueConverter.Convert(variable, result);
            if (converted.Quality == DataQuality.Good)
            {
                Interlocked.Increment(ref _totalReads);
            }
            else
            {
                Interlocked.Increment(ref _totalErrors);
                Volatile.Write(ref _lastError, $"{variable.Name}: {converted.Error}");
            }

            _writer.TryWrite(new AcquiredSample(
                variable.Id, _device.Id, converted.Value, converted.Raw, converted.Quality,
                result.SourceTimestamp ?? _clock.GetUtcNow(), converted.Error));
        }
    }

    private void PublishForAll(DataQuality quality, string reason)
    {
        var now = _clock.GetUtcNow();
        foreach (var variable in _variables)
        {
            _writer.TryWrite(new AcquiredSample(variable.Id, _device.Id, VariableValue.None, null, quality, now, reason));
        }
    }

    private void Fail(string message)
    {
        Interlocked.Increment(ref _totalErrors);
        Volatile.Write(ref _lastError, message);
    }

    private async Task<T> WithTimeout<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(_device.TimeoutMs));
        try
        {
            return await action(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Sem resposta em {_device.TimeoutMs} ms.");
        }
    }

    private Task<bool> WithTimeout(Func<CancellationToken, Task> action, CancellationToken ct) =>
        WithTimeout<bool>(
            async c =>
            {
                await action(c).ConfigureAwait(false);
                return true;
            },
            ct);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dispositivo '{DeviceName}' conectado.")]
    private static partial void LogConnected(ILogger logger, string deviceName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dispositivo '{DeviceName}' reconectado após {Attempts} tentativa(s).")]
    private static partial void LogReconnected(ILogger logger, string deviceName, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Falha de comunicação com '{DeviceName}' (tentativa {Attempt}). Nova tentativa em {DelayMs} ms.")]
    private static partial void LogCommunicationFailure(ILogger logger, Exception exception, string deviceName, int attempt, int delayMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erro ao desconectar '{DeviceName}'.")]
    private static partial void LogDisconnectFailure(ILogger logger, Exception exception, string deviceName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Dispositivo '{DeviceName}' não pode ser adquirido: {Reason}")]
    private static partial void LogDriverUnavailable(ILogger logger, string deviceName, string reason);
}
