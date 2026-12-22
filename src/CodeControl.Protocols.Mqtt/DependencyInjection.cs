using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeControl.Protocols.Mqtt;

public static class DependencyInjection
{
    /// <summary>Módulo MQTT completo (broker, conexões, driver, explorer, republicação). Requer <c>AddRuntime()</c>.</summary>
    public static IServiceCollection AddMqtt(this IServiceCollection services)
    {
        services.TryAddSingleton<MqttBrokerHost>();
        services.TryAddSingleton<MqttConnectionHub>();
        services.TryAddSingleton<MqttHopRegistry>();
        services.AddSingleton<IProtocolDriverProvider, MqttDriverProvider>();
        services.TryAddSingleton<MqttRuntimeService>();
        services.TryAddSingleton<IMqttRuntime>(sp => sp.GetRequiredService<MqttRuntimeService>());
        services.AddHostedService(sp => sp.GetRequiredService<MqttRuntimeService>());
        return services;
    }

    /// <summary>
    /// Só o protocolo no catálogo (formulários), sem broker nem conexões: usado pela interface quando o motor
    /// roda no serviço. As operações chegam ao serviço pelo pipe.
    /// </summary>
    public static IServiceCollection AddMqttProtocolCatalog(this IServiceCollection services)
    {
        services.AddSingleton<IProtocolDriverProvider, MqttCatalogProvider>();
        return services;
    }

    private sealed class MqttCatalogProvider : IProtocolDriverProvider
    {
        public ProtocolType Protocol => ProtocolType.Mqtt;

        public IProtocolDriver Create(Device device) =>
            throw new NotSupportedException("A comunicação MQTT é feita pelo serviço do DataHub, não pela interface.");
    }
}
