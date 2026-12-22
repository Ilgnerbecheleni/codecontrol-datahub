using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Core.Values;
using Microsoft.Extensions.Logging;

namespace CodeControl.Infrastructure.Ipc;

public sealed class PipeRuntimeClientOptions
{
    public string PipeName { get; set; } = RuntimeProtocol.DefaultPipeName;

    /// <summary>Frequência de consulta do estado (independente da frequência de aquisição do serviço).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Espera máxima entre tentativas de reconexão.</summary>
    public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Nome do usuário logado na interface, enviado nos comandos para auditoria no serviço.</summary>
    public Func<string?> CurrentUser { get; set; } = () => null;
}

/// <summary>
/// <see cref="IRuntimeClient"/> que conversa com o motor no serviço do Windows por Named Pipes.
/// <para>
/// Um laço em segundo plano consulta o serviço (<see cref="RuntimeCommand.Poll"/>) e guarda o
/// resultado em cache: as telas leem o cache de forma síncrona, sem esperar a rede/pipe. Se o
/// serviço cair, o cliente tenta reconectar sozinho (com espera crescente) e os valores passam a
/// aparecer como DISCONNECTED até a conexão voltar.
/// </para>
/// </summary>
public sealed partial class PipeRuntimeClient : IRuntimeClient, ILogFeed, IAsyncDisposable
{
    private const int LogCapacity = 2000;

    private readonly PipeRuntimeClientOptions _options;
    private readonly ILogger<PipeRuntimeClient> _logger;
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<LogEntry> _logs = new();
    private readonly Lock _logGate = new();
    private NamedPipeClientStream? _pipe;
    private Task? _loop;
    private long _nextId;
    private long _lastLogSequence;
    private long _logSequence;
    private long _reconnects;
    private bool _everConnected;
    private volatile RuntimePollResult? _last;
    private volatile RuntimeServerInfo? _server;
    private volatile bool _connected;
    private volatile string? _lastError;
    private double _lastRoundTripMs = double.NaN;
    private AcquisitionState _state = AcquisitionState.Stopped;

    public PipeRuntimeClient(PipeRuntimeClientOptions options, ILogger<PipeRuntimeClient> logger)
    {
        _options = options;
        _logger = logger;
    }

    public event EventHandler<AcquisitionStateChangedEventArgs>? StateChanged;

    public event EventHandler<LogEntry>? EntryAdded;

    public AcquisitionState State => _state;

    public bool IsConnected => _connected;

    public RuntimeServerInfo? Server => _server;

    public string HostDescription => _connected ? "Serviço do Windows" : "Serviço indisponível — reconectando";

    public RuntimeHostKind HostKind => RuntimeHostKind.Service;

    /// <summary>Tenta falar com o serviço uma vez. Usado na abertura da interface para escolher o modo.</summary>
    public static async Task<RuntimeServerInfo?> ProbeAsync(string pipeName, TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            var pipe = CreatePipe(pipeName);
            await using (pipe.ConfigureAwait(false))
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);
                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
                await RuntimeProtocol.WriteAsync(pipe, new RuntimeRequest(RuntimeProtocol.Version, 1, RuntimeCommand.Hello), cts.Token).ConfigureAwait(false);
                var response = await RuntimeProtocol.ReadAsync<RuntimeResponse>(pipe, cts.Token).ConfigureAwait(false);
                return response is { Ok: true, Server: { } server } ? server : null;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Inicia o laço de conexão/consulta. Retorna quando a primeira tentativa terminar.</summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_loop is not null)
        {
            return;
        }

        await TryConnectAsync(ct).ConfigureAwait(false);
        if (_connected)
        {
            await PollOnceAsync(ct).ConfigureAwait(false);
        }

        _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
    }

    /// <summary>Pede ao serviço para iniciar (ou retomar) a aquisição.</summary>
    public Task StartAsync(CancellationToken ct = default) => SendCommandAsync(RuntimeCommand.Start, ct);

    public Task PauseAsync(CancellationToken ct = default) => SendCommandAsync(RuntimeCommand.Pause, ct);

    public Task StopAsync(CancellationToken ct = default) => SendCommandAsync(RuntimeCommand.Stop, ct);

    public Task ReloadConfigurationAsync(CancellationToken ct = default) => SendCommandAsync(RuntimeCommand.Reload, ct);

    public async Task<ConnectionTestResult> TestConnectionAsync(Guid deviceId, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.TestConnection, ct, deviceId: deviceId).ConfigureAwait(false);
        return response.Test ?? new ConnectionTestResult(false, "O serviço não retornou o resultado do teste.", null, 0, 0);
    }

    public async Task<WriteValueResult> WriteValueAsync(Guid variableId, VariableValue value, string user, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.Write, ct, variableId: variableId, value: value).ConfigureAwait(false);
        return response.Write ?? new WriteValueResult(false, response.Error ?? "O serviço não retornou o resultado da escrita.");
    }

    public IReadOnlyList<VariableSnapshot> GetVariableSnapshots()
    {
        var last = _last;
        if (last is null)
        {
            return [];
        }

        // Sem conexão com o serviço, o último valor conhecido não pode parecer atual.
        return _connected ? last.Variables : [.. last.Variables.Select(v => v with { Quality = DataQuality.Disconnected })];
    }

    public IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses()
    {
        var last = _last;
        if (last is null)
        {
            return [];
        }

        return _connected ? last.Devices : [.. last.Devices.Select(d => d.State == DeviceConnectionState.Disabled ? d : d with { State = DeviceConnectionState.Disconnected })];
    }

    public RuntimeStatistics GetStatistics() =>
        _last?.Statistics is { } stats
            ? (_connected ? stats : stats with { ReadsPerSecond = 0, ActiveWorkers = 0 })
            : new RuntimeStatistics(AcquisitionState.Stopped, null, 0, 0, 0, 0, 0, 0, 0);

    public RuntimeConnectionInfo GetConnectionInfo()
    {
        var server = _server;
        return new RuntimeConnectionInfo(
            RuntimeHostKind.Service,
            _connected,
            $@"\\.\pipe\{_options.PipeName}",
            server?.ServerVersion,
            server?.ProcessId,
            server?.StartedAt,
            double.IsNaN(Volatile.Read(ref _lastRoundTripMs)) ? null : Volatile.Read(ref _lastRoundTripMs),
            Interlocked.Read(ref _reconnects),
            _lastError);
    }

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_logGate)
        {
            return [.. _logs];
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await DisconnectAsync().ConfigureAwait(false);
        _stop.Dispose();
        _io.Dispose();
    }

    /// <summary>Operação MQTT no serviço (usada por <see cref="PipeMqttRuntime"/>).</summary>
    public async Task<MqttResponse> SendMqttAsync(MqttRequest request, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.Mqtt, ct, mqtt: request).ConfigureAwait(false);
        return response.Mqtt ?? throw new InvalidDataException("O serviço não devolveu a resposta MQTT.");
    }

    /// <summary>Operação de armazenamento no serviço (usada por <see cref="PipeStorageRuntime"/>).</summary>
    public async Task<StorageResponse> SendStorageAsync(StorageRequest request, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.Storage, ct, storage: request).ConfigureAwait(false);
        return response.Storage ?? throw new InvalidDataException("O serviço não devolveu a resposta de armazenamento.");
    }

    public async Task<AlarmResponse> SendAlarmsAsync(AlarmRequest request, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.Alarms, ct, alarms: request).ConfigureAwait(false);
        return response.Alarms ?? throw new InvalidDataException("O serviço não devolveu a resposta de alarmes.");
    }

    public async Task<LicenseResponse> SendLicenseAsync(LicenseRequest request, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.License, ct, license: request).ConfigureAwait(false);
        return response.License ?? throw new InvalidDataException("O serviço não devolveu a situação da licença.");
    }

    public async Task<ReportResponse> SendReportsAsync(ReportRequest request, CancellationToken ct = default)
    {
        var response = await SendAsync(RuntimeCommand.Reports, ct, reports: request).ConfigureAwait(false);
        return response.Reports ?? throw new InvalidDataException("O serviço não devolveu a resposta de relatórios.");
    }

    private async Task SendCommandAsync(RuntimeCommand command, CancellationToken ct)
    {
        await SendAsync(command, ct).ConfigureAwait(false);
        // Atualiza o cache na hora, para a interface refletir o novo estado sem esperar o próximo ciclo.
        await PollOnceAsync(ct).ConfigureAwait(false);
    }

    private async Task<RuntimeResponse> SendAsync(
        RuntimeCommand command, CancellationToken ct, long logsAfter = 0, Guid? deviceId = null, Guid? variableId = null, VariableValue? value = null, MqttRequest? mqtt = null, StorageRequest? storage = null, AlarmRequest? alarms = null, ReportRequest? reports = null, LicenseRequest? license = null)
    {
        if (!_connected)
        {
            await TryConnectAsync(ct).ConfigureAwait(false);
            if (!_connected)
            {
                throw new InvalidOperationException($"O serviço CodeControl DataHub não está disponível. {_lastError}".Trim());
            }
        }

        var request = new RuntimeRequest(RuntimeProtocol.Version, Interlocked.Increment(ref _nextId), command, _options.CurrentUser(), logsAfter, deviceId, variableId, value, mqtt, storage, alarms, reports, license);
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pipe = _pipe ?? throw new InvalidOperationException("O serviço CodeControl DataHub não está disponível.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            timeout.CancelAfter(_options.RequestTimeout);
            var watch = Stopwatch.StartNew();
            await RuntimeProtocol.WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
            var response = await RuntimeProtocol.ReadAsync<RuntimeResponse>(pipe, timeout.Token).ConfigureAwait(false)
                           ?? throw new IOException("O serviço encerrou a conexão.");
            Volatile.Write(ref _lastRoundTripMs, watch.Elapsed.TotalMilliseconds);
            if (response.Id != request.Id)
            {
                throw new InvalidDataException("Resposta fora de ordem do serviço.");
            }

            if (!response.Ok)
            {
                throw new InvalidOperationException(response.Error ?? "O serviço recusou o comando.");
            }

            return response;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ObjectDisposedException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Pipe quebrado ou sem resposta: descarta a conexão; o laço reconecta.
            MarkDisconnected(ex is OperationCanceledException ? "Sem resposta do serviço." : ex.Message);
            await DisposePipeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Comunicação com o serviço perdida: {_lastError}", ex);
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_connected)
                {
                    await TryConnectAsync(ct).ConfigureAwait(false);
                    if (!_connected)
                    {
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, _options.MaxReconnectDelay.TotalMilliseconds));
                        continue;
                    }

                    delay = TimeSpan.FromMilliseconds(500);
                }

                await PollOnceAsync(ct).ConfigureAwait(false);
                await Task.Delay(_options.PollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                // Já registrado em MarkDisconnected; o próximo ciclo tenta reconectar.
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        if (!_connected)
        {
            return;
        }

        var response = await SendAsync(RuntimeCommand.Poll, ct, Interlocked.Read(ref _lastLogSequence)).ConfigureAwait(false);
        if (response.Poll is not { } poll)
        {
            return;
        }

        _last = poll;
        foreach (var entry in poll.Logs)
        {
            AddLog(entry);
        }

        if (poll.State != _state)
        {
            _state = poll.State;
            StateChanged?.Invoke(this, new AcquisitionStateChangedEventArgs(poll.State));
        }
    }

    private async Task TryConnectAsync(CancellationToken ct)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connected)
            {
                return;
            }

            await DisposePipeCoreAsync().ConfigureAwait(false);
            var pipe = CreatePipe(_options.PipeName);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_options.ConnectTimeout);
                await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                await RuntimeProtocol.WriteAsync(pipe, new RuntimeRequest(RuntimeProtocol.Version, Interlocked.Increment(ref _nextId), RuntimeCommand.Hello), timeout.Token).ConfigureAwait(false);
                var hello = await RuntimeProtocol.ReadAsync<RuntimeResponse>(pipe, timeout.Token).ConfigureAwait(false);
                if (hello is not { Ok: true, Server: { } server })
                {
                    throw new InvalidDataException(hello?.Error ?? "O serviço não respondeu à apresentação.");
                }

                if (_server is { } previous && (previous.ProcessId != server.ProcessId || previous.StartedAt != server.StartedAt))
                {
                    // Serviço reiniciado: a numeração dos logs dele recomeçou do zero.
                    lock (_logGate)
                    {
                        _lastLogSequence = 0;
                    }
                }

                _pipe = pipe;
                _server = server;
                _lastError = null;
                if (_everConnected)
                {
                    Interlocked.Increment(ref _reconnects);
                    LogReconnected(_logger, _options.PipeName);
                }
                else
                {
                    LogConnected(_logger, _options.PipeName, server.ServerVersion, server.ProcessId);
                }

                _everConnected = true;
                _connected = true;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                MarkDisconnected(ex switch
                {
                    OperationCanceledException or TimeoutException => "Serviço não encontrado (o serviço está instalado e em execução?).",
                    UnauthorizedAccessException => "Acesso ao serviço negado para este usuário do Windows.",
                    _ => ex.Message,
                });
            }
        }
        finally
        {
            _io.Release();
        }
    }

    private void MarkDisconnected(string reason)
    {
        var wasConnected = _connected;
        _connected = false;
        _lastError = reason;
        if (wasConnected)
        {
            LogDisconnected(_logger, reason);
        }
    }

    private async Task DisconnectAsync()
    {
        await _io.WaitAsync().ConfigureAwait(false);
        try
        {
            _connected = false;
            await DisposePipeCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _io.Release();
        }
    }

    // Chamado com _io já adquirido (dentro de SendAsync).
    private ValueTask DisposePipeAsync() => DisposePipeCoreAsync();

    private async ValueTask DisposePipeCoreAsync()
    {
        var pipe = _pipe;
        _pipe = null;
        if (pipe is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void AddLog(LogEntry remote)
    {
        LogEntry entry;
        lock (_logGate)
        {
            // Dois polls simultâneos (o do laço e o que segue um comando) podem trazer os mesmos logs.
            if (remote.Sequence <= _lastLogSequence)
            {
                return;
            }

            _lastLogSequence = remote.Sequence;
            entry = remote with { Sequence = ++_logSequence, Category = "Serviço · " + remote.Category };
            if (_logs.Count >= LogCapacity)
            {
                _logs.Dequeue();
            }

            _logs.Enqueue(entry);
        }

        EntryAdded?.Invoke(this, entry);
    }

    private static NamedPipeClientStream CreatePipe(string pipeName) =>
        new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);

    [LoggerMessage(Level = LogLevel.Information, Message = "Conectado ao serviço pelo pipe '{PipeName}' (versão {Version}, processo {ProcessId}).")]
    private static partial void LogConnected(ILogger logger, string pipeName, string version, int processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Conexão com o serviço restabelecida (pipe '{PipeName}').")]
    private static partial void LogReconnected(ILogger logger, string pipeName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão com o serviço perdida: {Reason}")]
    private static partial void LogDisconnected(ILogger logger, string reason);
}
