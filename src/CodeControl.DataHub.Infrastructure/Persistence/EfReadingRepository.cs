using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.EntityFrameworkCore;

namespace CodeControl.DataHub.Infrastructure.Persistence;

/// <summary>
/// Repositório de leituras, seguro como singleton: cria um DbContext curto por operação
/// via <see cref="IDbContextFactory{TContext}"/>.
/// </summary>
public sealed class EfReadingRepository(IDbContextFactory<DataHubDbContext> factory) : IReadingRepository
{
    /// <summary>Apaga em lotes para não segurar locks longos nem estourar o log de transação.</summary>
    public const int DeleteBatchSize = 10_000;

    public async Task AddBatchAsync(IReadOnlyCollection<Reading> readings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(readings);
        await using var db = await factory.CreateDbContextAsync(ct);
        db.ChangeTracker.AutoDetectChangesEnabled = false; // inserção em massa: sem detecção de mudanças
        db.Readings.AddRange(readings.Select(ToRow));
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Reading>> QueryAsync(ReadingQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await factory.CreateDbContextAsync(ct);
        var deviceId = query.Device.Value;
        var from = query.From.UtcDateTime;
        var to = query.To.UtcDateTime;

        var rows = db.Readings.AsNoTracking().Where(r => r.DeviceId == deviceId && r.ReceivedAt >= from && r.ReceivedAt <= to);
        if (query.Variable is { } variable)
        {
            var variableId = variable.Value;
            rows = rows.Where(r => r.VariableId == variableId);
        }

        var list = await rows.OrderBy(r => r.ReceivedAt).ThenBy(r => r.Id).Take(query.Limit).ToListAsync(ct);
        return [.. list.Select(ToReading)];
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var limit = cutoff.UtcDateTime;
        var total = 0;
        int deleted;
        do
        {
            var ids = db.Readings.Where(r => r.ReceivedAt < limit).OrderBy(r => r.Id).Select(r => r.Id).Take(DeleteBatchSize);
            deleted = await db.Readings.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
            total += deleted;
        }
        while (deleted == DeleteBatchSize);

        return total;
    }

    internal static ReadingRow ToRow(Reading r) => new()
    {
        DeviceId = r.DeviceId.Value,
        VariableId = r.VariableId.Value,
        ValueKind = r.Value.Kind,
        NumberValue = r.Value.Number,
        BoolValue = r.Value.Bool,
        TextValue = r.Value.Text,
        Quality = r.Quality,
        ReceivedAt = r.ReceivedAt.UtcDateTime,
        SourceTimestamp = r.SourceTimestamp?.UtcDateTime,
    };

    internal static Reading ToReading(ReadingRow row) => new(
        new DeviceId(row.DeviceId),
        new VariableId(row.VariableId),
        row.ValueKind switch
        {
            ValueKind.Bool => ReadingValue.FromBool(row.BoolValue!.Value),
            ValueKind.Number => ReadingValue.FromNumber(row.NumberValue!.Value),
            ValueKind.Text => ReadingValue.FromText(row.TextValue!),
            _ => ReadingValue.None,
        },
        row.Quality,
        new DateTimeOffset(DateTime.SpecifyKind(row.ReceivedAt, DateTimeKind.Utc)),
        row.SourceTimestamp is { } s ? new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)) : null);
}
