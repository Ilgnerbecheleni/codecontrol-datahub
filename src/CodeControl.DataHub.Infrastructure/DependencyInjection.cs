using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Application.Hub;
using CodeControl.DataHub.Application.Persistence;
using CodeControl.DataHub.Infrastructure.Messaging;
using CodeControl.DataHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

    public const string SqliteMigrationsAssembly = "CodeControl.DataHub.Migrations.Sqlite";
    public const string PostgresMigrationsAssembly = "CodeControl.DataHub.Migrations.Postgres";

    /// <summary>
    /// Persistência. O provider vem só da configuração (DataHub:Persistence:Provider), sem mudar código.
    /// Registre antes dos demais serviços, para as migrations rodarem primeiro na partida.
    /// </summary>
    public static IServiceCollection AddDataHubPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PersistenceOptions.SectionName);
        services.Configure<PersistenceOptions>(section);
        services.Configure<RetentionOptions>(configuration.GetSection(RetentionOptions.SectionName));
        var settings = section.Get<PersistenceOptions>() ?? new PersistenceOptions();

        services.AddDbContextFactory<DataHubDbContext>(o => ConfigureProvider(o, settings));
        services.TryAddScoped(sp => sp.GetRequiredService<IDbContextFactory<DataHubDbContext>>().CreateDbContext());

        services.AddScoped<EfDeviceRepository>();
        services.AddScoped<IDeviceRepository>(sp => sp.GetRequiredService<EfDeviceRepository>());
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<EfDeviceRepository>());
        services.AddSingleton<IReadingRepository, EfReadingRepository>();

        services.AddHostedService<DatabaseInitializer>();
        services.AddSingleton<RetentionService>();
        services.AddHostedService<RetentionHostedService>();
        return services;
    }

    public static void ConfigureProvider(DbContextOptionsBuilder options, PersistenceOptions settings)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);
        _ = settings.Provider switch
        {
            DatabaseProvider.Sqlite => options.UseSqlite(
                settings.ConnectionString, o => o.MigrationsAssembly(SqliteMigrationsAssembly)),
            DatabaseProvider.Postgres => options.UseNpgsql(
                settings.ConnectionString, o => o.MigrationsAssembly(PostgresMigrationsAssembly)),
            _ => throw new NotSupportedException($"Provider {settings.Provider} não suportado."),
        };
    }
}
