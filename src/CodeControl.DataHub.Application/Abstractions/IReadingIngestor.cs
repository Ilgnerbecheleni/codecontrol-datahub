using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Readings;

namespace CodeControl.DataHub.Application.Abstractions;

/// <summary>Entrada do DataHub: os workers entregam aqui as leituras brutas.</summary>
public interface IReadingIngestor
{
    ValueTask IngestAsync(DeviceSnapshot device, IReadOnlyList<RawReading> readings, CancellationToken ct);
}
