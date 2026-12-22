using CodeControl.Runtime.Calculated;
using CodeControl.Contracts;
using CodeControl.Runtime.Drivers;
using CodeControl.Runtime.Engine;
using CodeControl.Runtime.Ipc;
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
        services.AddSingleton<CalculationStateStore>();
        services.AddSingleton<IProtocolDriverProvider, CalculatedDriverProvider>();
        services.AddSingleton<ConnectionTester>();
        services.AddSingleton<AcquisitionEngine>();
        services.AddSingleton<IRuntimeClient>(sp => sp.GetRequiredService<AcquisitionEngine>());
        services.AddHostedService<RuntimeHostedService>();
        return services;
    }

    /// <summary>Só os drivers (lista de protocolos para formulários), sem motor: usado pela interface conectada ao serviço.</summary>
    public static IServiceCollection AddProtocolCatalog(this IServiceCollection services)
    {
        services.AddSingleton<IProtocolDriverRegistry, ProtocolDriverRegistry>();
        services.AddSingleton<IProtocolDriverProvider, SimulatorDriverProvider>();
        services.AddSingleton<IProtocolDriverProvider, CalculatedDriverProvider>();
        return services;
    }

    /// <summary>Servidor Named Pipes para a interface (usado pelo serviço do Windows).</summary>
    public static IServiceCollection AddRuntimePipeServer(this IServiceCollection services, Action<RuntimePipeOptions>? configure = null)
    {
        var options = new RuntimePipeOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<RuntimePipeServer>();
        services.AddHostedService(sp => sp.GetRequiredService<RuntimePipeServer>());
        return services;
    }
}
