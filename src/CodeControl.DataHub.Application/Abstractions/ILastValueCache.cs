using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Abstractions;

/// <summary>Último valor de cada variável. Valores antigos voltam com <see cref="Quality.Stale"/>.</summary>
public interface ILastValueCache
{
    /// <param name="staleAfter">Idade a partir da qual o valor é considerado Stale.</param>
    void Update(Reading reading, TimeSpan staleAfter);

    Reading? Get(DeviceId device, VariableId variable);

    IReadOnlyList<Reading> GetByDevice(DeviceId device);
}
