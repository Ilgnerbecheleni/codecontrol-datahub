using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeControl.DataHub.Infrastructure.Hosting;

/// <summary>
/// Liga o supervisor ao ciclo de vida da aplicação: reconcilia com o cadastro na partida,
/// a cada aviso de mudança e periodicamente. No desligamento, para todos os workers.
/// </summary>
public sealed partial class AcquisitionHostedService(
    IServiceScopeFactory scopes,
    DeviceSupervisor supervisor,
    AcquisitionSignal signal,
    TimeProvider time,
    IOptions<AcquisitionOptions> options,
    ILogger<AcquisitionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var devices = await scope.ServiceProvider.GetRequiredService<IDeviceRepository>().ListAsync(stoppingToken);
                var active = devices.Select(DeviceSnapshot.From).OfType<DeviceSnapshot>().ToList();
                await supervisor.ReconcileAsync(active, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // falha no cadastro não pode derrubar a aquisição em andamento
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogReconcileFailed(ex);
            }

            try
            {
                await signal.WaitAsync(options.Value.ReconcileInterval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await supervisor.StopAllAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao reconciliar devices ativos")]
    private partial void LogReconcileFailed(Exception ex);
}
