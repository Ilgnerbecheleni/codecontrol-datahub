using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Application.Hub;
using CodeControl.DataHub.Application.Persistence;
using CodeControl.DataHub.Infrastructure.Messaging;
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

    /// <summary>Núcleo do DataHub: normalização, barramento, cache e consumidor de persistência.</summary>
    public static IServiceCollection AddDataHubCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DataHubOptions>(configuration.GetSection(DataHubOptions.SectionName));
        services.Configure<BatchOptions>(configuration.GetSection(BatchOptions.SectionName));

        services.AddSingleton<ChannelReadingBus>();
        services.AddSingleton<IReadingBus>(sp => sp.GetRequiredService<ChannelReadingBus>());
        services.AddSingleton<ILastValueCache, InMemoryLastValueCache>();
        services.AddSingleton<IReadingIngestor, DataHubService>();
        services.AddSingleton<BatchingReadingWriter>();
        services.AddHostedService<PersistenceHostedService>();
        return services;
    }
}
