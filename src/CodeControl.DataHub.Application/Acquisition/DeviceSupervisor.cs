using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.Extensions.Logging;

namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>
/// Mantém um <see cref="DeviceWorker"/> por device ativo. A cada reconciliação compara o cadastro
/// com os workers rodando: inicia novos, para removidos/inativos e reinicia os que mudaram de configuração.
/// </summary>
public sealed partial class DeviceSupervisor(
    IDeviceConnectorFactory factory,
    IReadingIngestor ingestor,
    BackoffPolicy backoff,
    TimeProvider time,
    ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private readonly Dictionary<DeviceId, DeviceWorker> _workers = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ILogger _logger = loggerFactory.CreateLogger<DeviceSupervisor>();

    public async Task ReconcileAsync(IEnumerable<DeviceSnapshot> activeDevices, CancellationToken ct)
    {
        var desired = activeDevices.ToDictionary(d => d.Id);
        await _gate.WaitAsync(ct);
        try
        {
            List<KeyValuePair<DeviceId, DeviceWorker>> running;
            lock (_workers)
            {
                running = [.. _workers];
            }

            foreach (var (id, worker) in running)
            {
                if (!desired.TryGetValue(id, out var snapshot) || !snapshot.Equals(worker.Device))
                {
                    LogStopping(worker.Device.Name);
                    await worker.DisposeAsync();
                    lock (_workers)
                    {
                        _workers.Remove(id);
                    }
                }
            }

            foreach (var (id, snapshot) in desired)
            {
                if (_workers.ContainsKey(id))
                {
                    continue;
                }

                LogStarting(snapshot.Name, snapshot.Protocol);
                var worker = new DeviceWorker(
                    snapshot, factory, ingestor, backoff, time, loggerFactory.CreateLogger<DeviceWorker>());
                lock (_workers)
                {
                    _workers[id] = worker;
                }

                worker.Start(_shutdown.Token);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<DeviceConnectionState> GetStatuses()
    {
        lock (_workers)
        {
            return [.. _workers.Values.Select(w => w.State)];
        }
    }

    public Task<Result> WriteAsync(DeviceId deviceId, VariableId variableId, ReadingValue value, CancellationToken ct)
    {
        DeviceWorker? worker;
        lock (_workers)
        {
            _workers.TryGetValue(deviceId, out worker);
        }

        return worker is null
            ? Task.FromResult<Result>(Error.Conflict("device.notRunning", "O device não está ativo na aquisição."))
            : worker.WriteAsync(variableId, value, ct);
    }

    public Task StopAllAsync(CancellationToken ct) => ReconcileAsync([], ct);

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        await StopAllAsync(CancellationToken.None);
        _shutdown.Dispose();
        _gate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Iniciando aquisição do device {Device} ({Protocol})")]
    private partial void LogStarting(string device, ProtocolType protocol);

    [LoggerMessage(Level = LogLevel.Information, Message = "Parando aquisição do device {Device}")]
    private partial void LogStopping(string device);
}
