using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Infrastructure.Persistence;

/// <summary>
/// Formatos JSON usados nas colunas de conexão e endereço. Ficam na Infrastructure para o domínio
/// não depender de serialização. Ao ler, os objetos de valor são recriados pelas fábricas do domínio.
/// </summary>
internal static class PersistedJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(ConnectionSettings settings) => JsonSerializer.Serialize<ConnectionJson>(settings switch
    {
        ModbusTcpConnectionSettings m => new ModbusConnectionJson(
            m.Host, m.Port, m.UnitId, (int)m.Timeout.TotalMilliseconds, m.DefaultFunction, m.StartAddress),
        MqttConnectionSettings q => new MqttConnectionJson(
            q.BrokerHost, q.Port, q.ClientId, q.BaseTopic, q.Qos, q.UseTls, q.Credentials?.Username, q.Credentials?.PasswordSecretName),
        _ => throw new NotSupportedException(settings.GetType().Name),
    }, Options);

    public static ConnectionSettings DeserializeConnection(string json) =>
        JsonSerializer.Deserialize<ConnectionJson>(json, Options) switch
        {
            ModbusConnectionJson m => ModbusTcpConnectionSettings.Create(
                m.Host, m.Port, m.UnitId, TimeSpan.FromMilliseconds(m.TimeoutMs), m.DefaultFunction, m.StartAddress).Value,
            MqttConnectionJson q => MqttConnectionSettings.Create(
                q.BrokerHost, q.Port, q.ClientId, q.BaseTopic, q.Qos, q.UseTls,
                q.Username is null ? null : CredentialRef.Create(q.Username, q.PasswordSecretName!).Value).Value,
            _ => throw new JsonException("Conexão persistida inválida."),
        };

    public static string Serialize(VariableAddress address) => JsonSerializer.Serialize<AddressJson>(address switch
    {
        ModbusAddress m => new ModbusAddressJson(m.Offset, m.Function, m.StringLength, m.WordOrder),
        MqttTopicAddress t => new MqttAddressJson(t.Topic, t.JsonPath),
        _ => throw new NotSupportedException(address.GetType().Name),
    }, Options);

    public static VariableAddress DeserializeAddress(string json) =>
        JsonSerializer.Deserialize<AddressJson>(json, Options) switch
        {
            ModbusAddressJson m => ModbusAddress.Create(m.Offset, m.Function, m.StringLength, m.WordOrder).Value,
            MqttAddressJson t => MqttTopicAddress.Create(t.Topic, t.JsonPath).Value,
            _ => throw new JsonException("Endereço persistido inválido."),
        };

    public static string Serialize(Dictionary<string, string> metadata) => JsonSerializer.Serialize(metadata, Options);

    public static Dictionary<string, string> DeserializeMetadata(string json) =>
        new(JsonSerializer.Deserialize<Dictionary<string, string>>(json, Options) ?? [], StringComparer.OrdinalIgnoreCase);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "protocol")]
    [JsonDerivedType(typeof(ModbusConnectionJson), "ModbusTcp")]
    [JsonDerivedType(typeof(MqttConnectionJson), "Mqtt")]
    internal abstract record ConnectionJson;

    internal sealed record ModbusConnectionJson(
        string Host, int Port, int UnitId, int TimeoutMs, ModbusFunction DefaultFunction, int StartAddress) : ConnectionJson;

    internal sealed record MqttConnectionJson(
        string BrokerHost, int Port, string? ClientId, string? BaseTopic, MqttQos Qos, bool UseTls,
        string? Username, string? PasswordSecretName) : ConnectionJson;

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "protocol")]
    [JsonDerivedType(typeof(ModbusAddressJson), "ModbusTcp")]
    [JsonDerivedType(typeof(MqttAddressJson), "Mqtt")]
    internal abstract record AddressJson;

    internal sealed record ModbusAddressJson(int Offset, ModbusFunction? Function, int? StringLength, WordOrder WordOrder) : AddressJson;

    internal sealed record MqttAddressJson(string Topic, string? JsonPath) : AddressJson;
}
