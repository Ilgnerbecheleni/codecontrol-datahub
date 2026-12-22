using CodeControl.Core.Devices;
using CodeControl.Core.Variables;

namespace CodeControl.Core.Mqtt;

/// <summary>Regra estática contra loops de republicação (a dinâmica, por saltos, fica no motor).</summary>
public static class MqttLoopGuard
{
    /// <summary>
    /// Verdadeiro se a variável vem de um dispositivo MQTT que assina, no mesmo broker de destino, o tópico
    /// onde ela seria republicada: cada publicação voltaria como leitura e geraria outra publicação.
    /// </summary>
    public static bool LoopsBack(Guid? targetConnectionId, Device device, Variable variable, string topic)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(variable);
        if (device.Protocol != ProtocolType.Mqtt || string.IsNullOrWhiteSpace(variable.Address) || string.IsNullOrWhiteSpace(topic))
        {
            return false;
        }

        MqttDeviceSettings settings;
        try
        {
            settings = MqttDeviceSettings.Read(device.ConnectionSettingsJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        return settings.ConnectionId == targetConnectionId && MqttTopic.Matches(variable.Address.Trim(), topic);
    }
}
