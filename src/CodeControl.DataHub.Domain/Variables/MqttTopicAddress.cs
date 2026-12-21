using System.Text.RegularExpressions;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Domain.Variables;

/// <summary>
/// Endereço MQTT: tópico (relativo ao tópico base da conexão) e, opcionalmente,
/// o caminho do valor dentro de um payload JSON (ex.: "data.temperature" ou "values[0]").
/// </summary>
public sealed partial record MqttTopicAddress : VariableAddress
{
    public const int MaxTopicLength = 1024;

    private MqttTopicAddress(string topic, string? jsonPath)
    {
        Topic = topic;
        JsonPath = jsonPath;
    }

    public override ProtocolType Protocol => ProtocolType.Mqtt;

    public string Topic { get; }

    public string? JsonPath { get; }

    public static Result<MqttTopicAddress> Create(string topic, string? jsonPath = null)
    {
        var errors = new List<Error>();
        topic = topic?.Trim() ?? string.Empty;
        if (topic.Length == 0 || topic.Length > MaxTopicLength)
        {
            errors.Add(Error.Validation("mqtt.topic", $"O tópico é obrigatório e deve ter até {MaxTopicLength} caracteres."));
        }
        else if (topic.IndexOfAny(['+', '#', '\0']) >= 0)
        {
            errors.Add(Error.Validation("mqtt.topic", "O tópico de uma variável não pode conter curingas (+, #)."));
        }

        jsonPath = string.IsNullOrWhiteSpace(jsonPath) ? null : jsonPath.Trim();
        if (jsonPath is not null && !JsonPathRegex().IsMatch(jsonPath))
        {
            errors.Add(Error.Validation("mqtt.jsonPath", "Caminho JSON inválido. Use o formato 'a.b' ou 'a[0].b'."));
        }

        return errors.Count == 0 ? new MqttTopicAddress(topic, jsonPath) : Result<MqttTopicAddress>.Failure(errors);
    }

    [GeneratedRegex(@"^[A-Za-z_][\w]*(\.[A-Za-z_][\w]*|\[\d+\])*$")]
    private static partial Regex JsonPathRegex();
}
