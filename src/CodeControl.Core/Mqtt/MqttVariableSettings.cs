using System.Text.Json;
using CodeControl.Core.Common;
using CodeControl.Core.Variables;

namespace CodeControl.Core.Mqtt;

/// <summary>
/// Configuração MQTT de uma variável, guardada em <c>Variable.ProtocolSettingsJson</c>.
/// O tópico (ou filtro com + e #) fica em <c>Variable.Address</c>; aqui ficam o caminho no JSON,
/// o timestamp de origem e a escrita (publicação).
/// </summary>
public sealed record MqttVariableSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Caminho do valor no payload JSON (ex.: <c>$.temperatura</c>). Vazio ou "$" = payload inteiro (mensagem simples).</summary>
    public string? JsonPath { get; init; }

    /// <summary>Caminho de um timestamp de origem no mesmo payload (ISO 8601 ou época Unix em s/ms). Vazio = hora de recebimento.</summary>
    public string? TimestampPath { get; init; }

    /// <summary>Campo ausente na mensagem: true mantém o último valor (sem erro); false marca a variável como BAD.</summary>
    public bool IgnoreMissingField { get; init; }

    /// <summary>
    /// Descarta mensagens cujo timestamp de origem seja mais antigo que este limite (ms). Nulo = aceita qualquer idade.
    /// Mensagens mais antigas que a última aceita são sempre descartadas.
    /// </summary>
    public int? MaxMessageAgeMs { get; init; }

    /// <summary>Tópico de escrita (sem curingas). Vazio = usa o próprio tópico da variável, se não tiver curingas.</summary>
    public string? WriteTopic { get; init; }

    public bool WriteRetain { get; init; }

    public static MqttVariableSettings Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new MqttVariableSettings() : JsonSerializer.Deserialize<MqttVariableSettings>(json, Json) ?? new MqttVariableSettings();

    public string Write() => JsonSerializer.Serialize(this, Json);

    public JsonPath ValuePath => Mqtt.JsonPath.TryParse(JsonPath, out var path, out _) ? path : Mqtt.JsonPath.Root;

    public JsonPath? TimestampJsonPath =>
        !string.IsNullOrWhiteSpace(TimestampPath) && Mqtt.JsonPath.TryParse(TimestampPath, out var path, out _) ? path : null;

    /// <summary>Tópico efetivo de escrita, ou nulo se não houver um tópico concreto.</summary>
    public string? EffectiveWriteTopic(string? subscribeTopic)
    {
        if (!string.IsNullOrWhiteSpace(WriteTopic))
        {
            return WriteTopic.Trim();
        }

        return subscribeTopic is { Length: > 0 } && !MqttTopic.HasWildcards(subscribeTopic) ? subscribeTopic : null;
    }

    public IEnumerable<Error> Validate(Variable variable)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (MqttTopic.ValidateFilter(variable.Address?.Trim()) is { } topicError)
        {
            yield return Error.Validation(nameof(Variable.Address), topicError);
        }

        if (!Mqtt.JsonPath.TryParse(JsonPath, out _, out var pathError))
        {
            yield return Error.Validation(nameof(JsonPath), pathError);
        }

        if (!string.IsNullOrWhiteSpace(TimestampPath) && !Mqtt.JsonPath.TryParse(TimestampPath, out _, out var tsError))
        {
            yield return Error.Validation(nameof(TimestampPath), tsError);
        }

        if (MaxMessageAgeMs is < 100 or > 86_400_000)
        {
            yield return Error.Validation(nameof(MaxMessageAgeMs), "A idade máxima da mensagem deve estar entre 100 ms e 86400000 ms (24 h).");
        }

        if (!string.IsNullOrWhiteSpace(WriteTopic) && MqttTopic.ValidateTopicName(WriteTopic.Trim()) is { } writeError)
        {
            yield return Error.Validation(nameof(WriteTopic), writeError);
        }

        if (variable.AllowWrite && EffectiveWriteTopic(variable.Address?.Trim()) is null)
        {
            yield return Error.Validation(nameof(WriteTopic), "Para escrever, informe um tópico de escrita sem curingas.");
        }
    }
}
