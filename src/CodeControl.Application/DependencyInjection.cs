using CodeControl.Application.Alarms;
using CodeControl.Application.Configuration;
using CodeControl.Application.Dashboards;
using CodeControl.Application.Devices;
using CodeControl.Application.History;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Security;
using CodeControl.Application.Storage;
using CodeControl.Application.Values;
using CodeControl.Application.Variables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeControl.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IUserSession, UserSession>();
        services.AddSingleton<IConfigurationChangeNotifier, ConfigurationChangeNotifier>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<DeviceService>();
        services.AddSingleton<Api.RestApiService>();
        services.AddSingleton<VariableService>();
        services.AddSingleton<ValueWriteService>();
        services.AddSingleton<MqttConfigurationService>();
        services.AddSingleton<MqttOperationsService>();
        services.AddSingleton<StorageConfigurationService>();
        services.AddSingleton<HistoryExportService>();
        services.AddSingleton<DashboardService>();
        services.AddSingleton<Reports.ReportService>();
        services.AddSingleton<AlarmConfigurationService>();
        services.AddSingleton<UserManagementService>();
        services.AddSingleton<SecurityPolicyService>();
        services.AddSingleton<AlarmOperationsService>();
        return services;
    }
}
