using CodeControl.Contracts;
using CodeControl.Runtime.Drivers;
using CodeControl.Runtime.Engine;
using CodeControl.Runtime.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeControl.Runtime;

public static class DependencyInjection
{
    public static IServiceCollection AddRuntime(this IServiceCollection services, Action<RuntimeOptions>? configure = null)
    {
        var options = new RuntimeOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IProtocolDriverRegistry, ProtocolDriverRegistry>();
        services.AddSingleton<IProtocolDriverProvider, SimulatorDriverProvider>();
        services.AddSingleton<ConnectionTester>();
        services.AddSingleton<AcquisitionEngine>();
        services.AddSingleton<IRuntimeClient>(sp => sp.GetRequiredService<AcquisitionEngine>());
        services.AddHostedService<RuntimeHostedService>();
        return services;
    }
}
