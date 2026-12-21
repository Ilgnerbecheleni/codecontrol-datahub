using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Infrastructure.Connectors;

/// <summary>
/// Escolhe o conector pelo protocolo do device entre os <see cref="IConnectorProvider"/> registrados.
/// Novo protocolo: implementar um provider e registrar no DI. Esta classe não muda (aberto/fechado).
/// </summary>
public sealed class DeviceConnectorFactory : IDeviceConnectorFactory
{
    private readonly Dictionary<ProtocolType, IConnectorProvider> _providers;

    public DeviceConnectorFactory(IEnumerable<IConnectorProvider> providers) =>
        _providers = providers.ToDictionary(p => p.Protocol);

    public bool Supports(ProtocolType protocol) => _providers.ContainsKey(protocol);

    public IDeviceConnector Create(DeviceSnapshot device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return _providers.TryGetValue(device.Protocol, out var provider)
            ? provider.Create(device)
            : throw new NotSupportedException($"Protocolo {device.Protocol} ainda não tem conector implementado.");
    }
}
