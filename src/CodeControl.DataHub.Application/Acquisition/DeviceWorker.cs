using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.Extensions.Logging;

namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>
/// Laço de aquisição de UM device: conecta, lê no intervalo configurado (ou assina, para conectores
/// por evento) e reconecta com backoff. Todas as falhas ficam contidas aqui: um device com problema
/// nunca derruba a coleta dos outros.
/// </summary>
public sealed partial class DeviceWorker : IAsyncDisposable
{
    private readonly IDeviceConnectorFactory _factory;
    private readonly IReadingIngestor _ingestor;
    private readonly BackoffPolicy _backoff;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _stateLock = new();
    private CancellationTokenSource? _cts;
    private Task _running = Task.CompletedTask;
    private IDeviceConnector? _connector;
    private DeviceConnectionState _state;

    public DeviceWorker(
        DeviceSnapshot device,
        IDeviceConnectorFactory factory,
        IReadingIngestor ingestor,
        BackoffPolicy backoff,
        TimeProvider time,
        ILogger<DeviceWorker> logger)
    {
        Device = device;
        _factory = factory;
        _ingestor = ingestor;
        _backoff = backoff;
        _time = time;
        _logger = logger;
        _state = new DeviceConnectionState(
            device.Id.Value, device.Name, device.Protocol, ConnectorStatus.Disconnected, 0, null, null, null);
    }

    public DeviceSnapshot Device { get; }

    public DeviceConnectionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public void Start(CancellationToken stoppingToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var token = _cts.Token;
        _running = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync();
        try
        {
            await _running;
        }
        catch (OperationCanceledException)
        {
            // esperado no desligamento
        }
    }

    /// <summary>Escreve numa variável usando a conexão do worker.</summary>
    public async Task<Result> WriteAsync(VariableId variableId, ReadingValue value, CancellationToken ct)
    {
        var variable = Device.Variables.FirstOrDefault(v => v.Id == variableId);
        if (variable is null)
        {
            return Error.NotFound("variable.notFound", $"Variável {variableId} não encontrada no device.");
        }

        if (!variable.Access.CanWrite())
        {
            return Error.Validation("variable.access", $"A variável '{variable.Name}' é somente leitura.");
        }

        var connector = _connector;
        if (connector is null || connector.Status != ConnectorStatus.Connected)
        {
            return Error.Conflict("device.notConnected", $"O device '{Device.Name}' não está conectado.");
        }

        return await connector.WriteAsync(variable, value, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts?.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        IDeviceConnector connector;
        try
        {
            connector = _factory.Create(Device);
        }
#pragma warning disable CA1031 // qualquer falha ao criar o conector deixa só este device em Faulted
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogConnectorUnavailable(ex, Device.Name);
            SetState(s => s with { Status = ConnectorStatus.Faulted, LastError = ex.Message });
            return;
        }

        await using (connector)
        {
            _connector = connector;
            await RunConnectionLoopAsync(connector, ct);
            _connector = null;
            await SafeDisconnectAsync(connector);
            SetState(s => s with { Status = ConnectorStatus.Disconnected, ConnectedSince = null });
        }
    }

    private async Task RunConnectionLoopAsync(IDeviceConnector connector, CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SetState(s => s with { Status = attempt == 0 ? ConnectorStatus.Connecting : ConnectorStatus.Reconnecting });
                await connector.ConnectAsync(ct);
                attempt = 0;
                SetState(s => s with
                {
                    Status = ConnectorStatus.Connected, ReconnectAttempts = 0, LastError = null, ConnectedSince = _time.GetUtcNow(),
                });
                LogConnected(Device.Name);

                await AcquireAsync(connector, ct);
                SetState(s => s with { LastError = "Conexão perdida." });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // isolamento: nenhuma exceção sai do worker
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogConnectionFailed(ex, Device.Name, attempt + 1);
                SetState(s => s with { LastError = ex.Message });
            }

            await SafeDisconnectAsync(connector);
            await IngestSafeAsync([.. Device.ReadableVariables.Select(v => RawReading.Failed(v.Id, Quality.Bad))], ct);

            attempt++;
            TimeSpan wait;
            if (attempt > _backoff.MaxAttempts)
            {
                LogFaulted(Device.Name, _backoff.MaxAttempts, _backoff.Cooldown);
                SetState(s => s with { Status = ConnectorStatus.Faulted, ConnectedSince = null, ReconnectAttempts = attempt - 1 });
                wait = _backoff.Cooldown;
                attempt = 0;
            }
            else
            {
                SetState(s => s with { Status = ConnectorStatus.Reconnecting, ConnectedSince = null, ReconnectAttempts = attempt });
                wait = _backoff.GetDelay(attempt);
            }

            try
            {
                await Task.Delay(wait, _time, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Retorna normalmente quando a conexão cai; lança em erro inesperado.</summary>
    private async Task AcquireAsync(IDeviceConnector connector, CancellationToken ct)
    {
        var variables = Device.ReadableVariables;

        if (connector is ISubscribableConnector subscribable)
        {
            await foreach (var reading in subscribable.SubscribeAsync(variables, ct))
            {
                await IngestSafeAsync([reading], ct);
            }

            return;
        }

        using var timer = new PeriodicTimer(Device.ReadInterval, _time);
        do
        {
            var readings = await connector.ReadAsync(variables, ct);
            await IngestSafeAsync(readings, ct);
            if (connector.Status != ConnectorStatus.Connected)
            {
                return;
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task IngestSafeAsync(IReadOnlyList<RawReading> readings, CancellationToken ct)
    {
        if (readings.Count == 0)
        {
            return;
        }

        if (readings.Any(r => r.Quality == Quality.Good))
        {
            SetState(s => s with { LastGoodReadAt = _time.GetUtcNow() });
        }

        try
        {
            await _ingestor.IngestAsync(Device, readings, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // falha no consumidor não pode parar a aquisição
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogIngestFailed(ex, Device.Name);
        }
    }

    private async Task SafeDisconnectAsync(IDeviceConnector connector)
    {
        try
        {
            await connector.DisconnectAsync(CancellationToken.None);
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDisconnectFailed(ex, Device.Name);
        }
    }

    private void SetState(Func<DeviceConnectionState, DeviceConnectionState> change)
    {
        lock (_stateLock)
        {
            _state = change(_state);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Device {Device} conectado")]
    private partial void LogConnected(string device);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Falha de conexão/leitura no device {Device} (tentativa {Attempt})")]
    private partial void LogConnectionFailed(Exception ex, string device, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Device {Device} em Faulted após {Attempts} tentativas; nova rodada em {Cooldown}")]
    private partial void LogFaulted(string device, int attempts, TimeSpan cooldown);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sem conector para o device {Device}")]
    private partial void LogConnectorUnavailable(Exception ex, string device);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao entregar leituras do device {Device} ao DataHub")]
    private partial void LogIngestFailed(Exception ex, string device);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Falha ao desconectar o device {Device}")]
    private partial void LogDisconnectFailed(Exception ex, string device);
}
