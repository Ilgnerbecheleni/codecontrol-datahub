using CodeControl.Core.Abstractions;
using CodeControl.Storage.Repositories;
using CodeControl.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Storage;

public static class DependencyInjection
{
    /// <summary>Registra o banco de configurações (SQLite) e os repositórios Dapper.</summary>
    public static IServiceCollection AddConfigStorage(this IServiceCollection services, string databasePath)
    {
        services.AddSingleton(new ConfigDatabaseOptions { DatabasePath = databasePath });
        services.AddSingleton<ConfigDatabase>();
        services.AddSingleton<ConfigDatabaseMigrator>();
        services.AddSingleton<IDeviceRepository, DeviceRepository>();
        services.AddSingleton<IVariableRepository, VariableRepository>();
        services.AddSingleton<IUserRepository, UserRepository>();
        services.AddSingleton<IAuditRepository, AuditRepository>();
        services.AddSingleton<IAccessLogRepository, AccessLogRepository>();
        services.AddSingleton<ISettingsRepository, SettingsRepository>();
        services.AddSingleton<IMqttConnectionRepository, MqttConnectionRepository>();
        services.AddSingleton<IMqttPublicationRepository, MqttPublicationRepository>();
        services.AddSingleton<IExternalDatabaseRepository, ExternalDatabaseRepository>();
        services.AddSingleton<IStorageTableRepository, StorageTableRepository>();
        services.AddSingleton<ISchemaChangeRepository, SchemaChangeRepository>();
        services.AddSingleton<IDashboardRepository, DashboardRepository>();
        services.AddSingleton<IAlarmRepository, AlarmRepository>();
        services.AddSingleton<INotificationGroupRepository, NotificationGroupRepository>();
        services.AddSingleton<IUserGroupRepository, UserGroupRepository>();
        services.AddSingleton<IReportRepository, ReportRepository>();
        return services;
    }
}
