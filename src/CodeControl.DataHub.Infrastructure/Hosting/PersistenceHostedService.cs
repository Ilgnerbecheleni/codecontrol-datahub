using CodeControl.DataHub.Application.Persistence;
using Microsoft.Extensions.Hosting;

namespace CodeControl.DataHub.Infrastructure.Hosting;

/// <summary>Roda o consumidor de persistência em background. No desligamento, ele faz o flush final.</summary>
public sealed class PersistenceHostedService(BatchingReadingWriter writer) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => writer.RunAsync(stoppingToken);
}
