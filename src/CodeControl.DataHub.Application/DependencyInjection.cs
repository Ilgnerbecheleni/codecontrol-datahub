using CodeControl.DataHub.Application.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.DataHub.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddDataHubApplication(this IServiceCollection services)
    {
        services.AddScoped<DeviceCatalogService>();
        return services;
    }
}
