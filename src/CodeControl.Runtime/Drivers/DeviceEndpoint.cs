using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;

namespace CodeControl.Runtime.Drivers;

/// <summary>Texto curto de "onde está o equipamento", para telas e diagnóstico.</summary>
public static class DeviceEndpoint
{
    public static string Describe(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.Protocol.IsModbus())
        {
            return device.Protocol == ProtocolType.Simulator ? "Simulador interno" : device.Protocol.DisplayName();
        }

        try
        {
            return ModbusDeviceSettings.Read(device.ConnectionSettingsJson).Describe(device.Protocol);
        }
        catch (System.Text.Json.JsonException)
        {
            return "configuração inválida";
        }
    }
}
