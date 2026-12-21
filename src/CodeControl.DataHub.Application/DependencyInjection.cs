using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Application.Devices;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeControl.DataHub.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddDataHubApplication(this IServiceCollection services)
    {
        services.AddScoped<DeviceCatalogService>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AcquisitionSignal>();
        services.AddSingleton<IDeviceChangeNotifier>(sp => sp.GetRequiredService<AcquisitionSignal>());
        services.AddSingleton(sp => new BackoffPolicy(sp.GetRequiredService<IOptions<AcquisitionOptions>>().Value));
        services.AddSingleton<DeviceSupervisor>();
        return services;
    }
}
