using System.Collections.Concurrent;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Infrastructure.Messaging;

/// <summary>
/// Cache do último valor por (device, variável). Thread-safe (ConcurrentDictionary).
/// A qualidade Stale é calculada na consulta, comparando a idade com o limite de cada variável.
/// </summary>
public sealed class InMemoryLastValueCache(TimeProvider time) : ILastValueCache
{
    private readonly ConcurrentDictionary<(DeviceId, VariableId), Entry> _entries = new();

    public void Update(Reading reading, TimeSpan staleAfter)
    {
        ArgumentNullException.ThrowIfNull(reading);
        _entries.AddOrUpdate(
            (reading.DeviceId, reading.VariableId),
            _ => new Entry(reading, staleAfter),
            (_, current) => PreferNewer(current, new Entry(reading, staleAfter)));
    }

    public Reading? Get(DeviceId device, VariableId variable) =>
        _entries.TryGetValue((device, variable), out var entry) ? WithStaleness(entry) : null;

    public IReadOnlyList<Reading> GetByDevice(DeviceId device) =>
        [.. _entries.Where(e => e.Key.Item1 == device).Select(e => WithStaleness(e.Value))];

    /// <summary>Uma leitura ruim não apaga um valor bom: guardamos a qualidade nova, mas mantemos o último valor.</summary>
    private static Entry PreferNewer(Entry current, Entry incoming)
    {
        if (incoming.Reading.Quality == Quality.Good || current.Reading.Value.Kind == ValueKind.None)
        {
            return incoming;
        }

        return incoming with { Reading = incoming.Reading with { Value = current.Reading.Value } };
    }

    private Reading WithStaleness(Entry entry) =>
        entry.Reading.Quality == Quality.Good && time.GetUtcNow() - entry.Reading.ReceivedAt > entry.StaleAfter
            ? entry.Reading with { Quality = Quality.Stale }
            : entry.Reading;

    private sealed record Entry(Reading Reading, TimeSpan StaleAfter);
}
