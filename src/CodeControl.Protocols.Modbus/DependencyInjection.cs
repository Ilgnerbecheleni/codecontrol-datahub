using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeControl.Protocols.Modbus;

public static class DependencyInjection
{
    /// <summary>Registra os drivers Modbus TCP e RTU (e o gerenciador de portas seriais compartilhadas).</summary>
    public static IServiceCollection AddModbus(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SerialPortHub>();
        services.AddSingleton<IProtocolDriverProvider, ModbusTcpDriverProvider>();
        services.AddSingleton<IProtocolDriverProvider, ModbusRtuDriverProvider>();
        return services;
    }
}
