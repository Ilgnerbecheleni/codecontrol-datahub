using CodeControl.DataHub.Application.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeControl.DataHub.Application.Persistence;

/// <summary>Política de retenção: apaga leituras mais antigas que <see cref="RetentionOptions.Days"/>.</summary>
public sealed class RetentionService(IReadingRepository repository, TimeProvider time, IOptions<RetentionOptions> options)
{
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled || settings.Days <= 0)
        {
            return 0;
        }

        var cutoff = time.GetUtcNow().AddDays(-settings.Days);
        return await repository.DeleteOlderThanAsync(cutoff, ct);
    }
}
