using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Abstractions;

public sealed record ReadingQuery(
    DeviceId Device,
    VariableId? Variable,
    DateTimeOffset From,
    DateTimeOffset To,
    int Limit = 1000);

/// <summary>
/// Persistência de leituras. Usada por um consumidor em background, então a implementação
/// precisa ser segura para uso como singleton (ex.: DbContext por operação).
/// </summary>
public interface IReadingRepository
{
    Task AddBatchAsync(IReadOnlyCollection<Reading> readings, CancellationToken ct);

    Task<IReadOnlyList<Reading>> QueryAsync(ReadingQuery query, CancellationToken ct);

    /// <summary>Apaga leituras recebidas antes de <paramref name="cutoff"/>. Retorna quantas foram apagadas.</summary>
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct);
}
