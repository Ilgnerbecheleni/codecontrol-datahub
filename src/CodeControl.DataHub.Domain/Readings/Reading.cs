using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Domain.Readings;

/// <summary>Leitura normalizada de uma variável. Imutável.</summary>
/// <param name="SourceTimestamp">Timestamp informado pelo device, quando houver.</param>
/// <param name="ReceivedAt">Momento em que o DataHub recebeu a leitura.</param>
public sealed record Reading(
    DeviceId DeviceId,
    VariableId VariableId,
    ReadingValue Value,
    Quality Quality,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? SourceTimestamp = null)
{
    public static Reading Failed(DeviceId device, VariableId variable, Quality quality, DateTimeOffset receivedAt) =>
        new(device, variable, ReadingValue.None, quality, receivedAt);
}
