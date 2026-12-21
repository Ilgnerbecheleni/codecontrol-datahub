using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Readings;
using Microsoft.Extensions.Options;

namespace CodeControl.DataHub.Application.Hub;

/// <summary>
/// Núcleo do DataHub: recebe leituras brutas dos workers, normaliza, atualiza o cache de último
/// valor e publica no barramento. O cache é atualizado aqui (e não como consumidor do barramento)
/// para que a API sempre veja o valor mais recente, mesmo se uma fila estiver cheia.
/// </summary>
public sealed class DataHubService(
    IReadingBus bus,
    ILastValueCache cache,
    TimeProvider time,
    IOptions<DataHubOptions> options) : IReadingIngestor
{
    public ValueTask IngestAsync(DeviceSnapshot device, IReadOnlyList<RawReading> readings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(readings);

        var receivedAt = time.GetUtcNow();
        var staleAfter = device.ReadInterval * options.Value.StaleFactor;

        foreach (var raw in readings)
        {
            var variable = device.Variables.FirstOrDefault(v => v.Id == raw.VariableId);
            if (variable is null)
            {
                continue; // variável removida enquanto a leitura estava em voo
            }

            var reading = ReadingNormalizer.Normalize(device, variable, raw, receivedAt);
            cache.Update(reading, staleAfter);
            bus.Publish(reading);
        }

        return ValueTask.CompletedTask;
    }
}
