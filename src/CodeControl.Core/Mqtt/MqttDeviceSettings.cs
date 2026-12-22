using System.Text.Json;
using CodeControl.Core.Common;

namespace CodeControl.Core.Mqtt;

/// <summary>
/// Configuração de um dispositivo MQTT, guardada em <c>Device.ConnectionSettingsJson</c>.
/// O dispositivo não abre conexão própria: ele usa o broker interno ou uma conexão externa cadastrada,
/// compartilhada por todos os dispositivos que a escolherem (seção 12).
/// </summary>
public sealed record MqttDeviceSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Conexão externa cadastrada. Nulo = broker interno do DataHub.</summary>
    public Guid? ConnectionId { get; init; }

    /// <summary>QoS das assinaturas (0, 1 ou 2).</summary>
    public int Qos { get; init; } = 1;

    public bool UsesInternalBroker => ConnectionId is null;

    public static MqttDeviceSettings Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new MqttDeviceSettings() : JsonSerializer.Deserialize<MqttDeviceSettings>(json, Json) ?? new MqttDeviceSettings();

    public string Write() => JsonSerializer.Serialize(this, Json);

    public IEnumerable<Error> Validate()
    {
        if (Qos is < 0 or > 2)
        {
            yield return Error.Validation(nameof(Qos), "O QoS deve ser 0, 1 ou 2.");
        }
    }
}
