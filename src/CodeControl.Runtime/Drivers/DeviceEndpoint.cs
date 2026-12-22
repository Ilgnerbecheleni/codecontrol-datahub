using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Mqtt;

namespace CodeControl.Runtime.Drivers;

/// <summary>Texto curto de "onde está o equipamento", para telas e diagnóstico.</summary>
public static class DeviceEndpoint
{
    public static string Describe(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Protocol == ProtocolType.Mqtt)
        {
            try
            {
                var settings = MqttDeviceSettings.Read(device.ConnectionSettingsJson);
                return settings.UsesInternalBroker ? $"Broker interno · QoS {settings.Qos}" : $"Broker externo · QoS {settings.Qos}";
            }
            catch (System.Text.Json.JsonException)
            {
                return "configuração inválida";
            }
        }

        if (device.Protocol == ProtocolType.EtherNetIp)
        {
            try
            {
                return Core.Rockwell.RockwellDeviceSettings.Read(device.ConnectionSettingsJson).Describe();
            }
            catch (System.Text.Json.JsonException)
            {
                return "configuração inválida";
            }
        }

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
