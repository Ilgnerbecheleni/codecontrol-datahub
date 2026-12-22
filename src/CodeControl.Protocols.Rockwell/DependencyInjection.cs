using CodeControl.Core.Devices;
using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeControl.Protocols.Rockwell;

public static class DependencyInjection
{
    /// <summary>Registra o driver Rockwell EtherNet/IP (ControlLogix, CompactLogix, Micro800).</summary>
    public static IServiceCollection AddRockwell(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IProtocolDriverProvider, RockwellDriverProvider>();
        return services;
    }

    /// <summary>Só o protocolo no catálogo dos formulários: a interface em modo serviço não fala com o CLP.</summary>
    public static IServiceCollection AddRockwellProtocolCatalog(this IServiceCollection services)
    {
        services.AddSingleton<IProtocolDriverProvider, RockwellCatalogProvider>();
        return services;
    }

    private sealed class RockwellCatalogProvider : IProtocolDriverProvider
    {
        public ProtocolType Protocol => ProtocolType.EtherNetIp;

        public IProtocolDriver Create(Device device) =>
            throw new NotSupportedException("A comunicação EtherNet/IP é feita pelo serviço do DataHub, não pela interface.");
    }
}
