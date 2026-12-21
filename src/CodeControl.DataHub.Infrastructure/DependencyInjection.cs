using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Infrastructure.Connectors;
using CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;
using CodeControl.DataHub.Infrastructure.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.DataHub.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Conectores, factory e serviço de aquisição em background.</summary>
    public static IServiceCollection AddDataHubAcquisition(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AcquisitionOptions>(configuration.GetSection(AcquisitionOptions.SectionName));

        // Um provider por protocolo. MQTT entra aqui quando for implementado.
        services.AddSingleton<IConnectorProvider, ModbusTcpConnectorProvider>();
        services.AddSingleton<IDeviceConnectorFactory, DeviceConnectorFactory>();

        services.AddHostedService<AcquisitionHostedService>();
        return services;
    }
}
