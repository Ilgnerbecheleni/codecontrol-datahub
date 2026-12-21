using CodeControl.DataHub.Application.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeControl.DataHub.Infrastructure.Hosting;

/// <summary>Roda a retenção periodicamente. Uma falha só é registrada; a próxima rodada tenta de novo.</summary>
public sealed partial class RetentionHostedService(
    RetentionService retention,
    TimeProvider time,
    IOptions<RetentionOptions> options,
    ILogger<RetentionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.RunEvery, time);
        do
        {
            try
            {
                var deleted = await retention.RunOnceAsync(stoppingToken);
                if (deleted > 0)
                {
                    LogDeleted(deleted, options.Value.Days);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Retenção: {Count} leituras com mais de {Days} dias apagadas")]
    private partial void LogDeleted(int count, int days);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha na limpeza de retenção")]
    private partial void LogFailed(Exception ex);
}
