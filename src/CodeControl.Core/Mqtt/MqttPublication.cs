using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodeControl.Core.Common;
using CodeControl.Core.Values;

namespace CodeControl.Core.Mqtt;

public enum PublicationPayloadFormat
{
    /// <summary>Só o valor, como texto ("850.5", "true").</summary>
    Value,

    /// <summary>Um objeto JSON por variável: device, variable, value, unit, quality, timestamp.</summary>
    Json,

    /// <summary>Texto definido pelo usuário com marcadores {{value}}, {{device}}...</summary>
    Template,

    /// <summary>Uma única mensagem JSON com todas as variáveis da republicação.</summary>
    GroupedJson,
}

public enum PublicationTrigger
{
    /// <summary>Publica a cada intervalo, mesmo sem mudança.</summary>
    Interval,

    /// <summary>Publica quando o valor ou a qualidade mudam (respeitando o intervalo mínimo).</summary>
    OnChange,

    /// <summary>Publica na mudança e também a cada intervalo (mensagem de "vida").</summary>
    IntervalAndChange,
}

/// <summary>
/// Republicação (gateway, seção 26): envia variáveis adquiridas de qualquer protocolo para um broker MQTT.
/// Ex.: CLP Modbus TCP → DataHub → broker externo → plataforma em nuvem.
/// </summary>
public sealed class MqttPublication
{
    public const int MaxNameLength = 100;
    public const int MaxTemplateLength = 8000;

    /// <summary>Saltos máximos entre DataHubs (propriedade MQTT 5 <c>x-codecontrol-hops</c>): proteção contra loops.</summary>
    public const int MaxHops = 3;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    /// <summary>Broker de destino. Nulo = broker interno.</summary>
    public Guid? ConnectionId { get; set; }

    public IReadOnlyList<Guid> VariableIds { get; set; } = [];

    /// <summary>Tópico de destino; aceita {device}, {variable} e {group}. Ex.: <c>datahub/{device}/{variable}</c>.</summary>
    public string TopicTemplate { get; set; } = "datahub/{device}/{variable}";

    public int Qos { get; set; } = 1;

    public bool Retain { get; set; }

    public PublicationTrigger Trigger { get; set; } = PublicationTrigger.OnChange;

    /// <summary>Intervalo de publicação periódica e, na publicação por mudança, o intervalo mínimo entre mensagens.</summary>
    public int IntervalMs { get; set; } = 1000;

    public PublicationPayloadFormat Format { get; set; } = PublicationPayloadFormat.Json;

    public string? Template { get; set; }

    /// <summary>Publica também quando a qualidade não é GOOD (com o último valor e a qualidade real).</summary>
    public bool PublishBadQuality { get; set; } = true;

    /// <summary>
    /// Buffer offline (store and forward): com o broker fora, guarda as mensagens no buffer.db e as reenvia em ordem
    /// quando ele volta, com o horário original no payload. Desligado = mensagens do período sem broker são puladas (e contadas).
    /// </summary>
    public bool BufferOffline { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsGrouped => Format == PublicationPayloadFormat.GroupedJson;

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return Error.Validation(nameof(Name), "Informe o nome da republicação.");
        }
        else if (Name.Trim().Length > MaxNameLength)
        {
            yield return Error.Validation(nameof(Name), $"O nome deve ter no máximo {MaxNameLength} caracteres.");
        }

        if (VariableIds.Count == 0)
        {
            yield return Error.Validation(nameof(VariableIds), "Selecione pelo menos uma variável para publicar.");
        }

        var sample = PublicationTopic.Render(TopicTemplate ?? string.Empty, "dispositivo", "variavel", "grupo");
        if (string.IsNullOrWhiteSpace(TopicTemplate))
        {
            yield return Error.Validation(nameof(TopicTemplate), "Informe o tópico de destino.");
        }
        else if (MqttTopic.ValidateTopicName(sample) is { } topicError)
        {
            yield return Error.Validation(nameof(TopicTemplate), topicError);
        }
        else if (IsGrouped && TopicTemplate.Contains("{variable}", StringComparison.Ordinal))
        {
            yield return Error.Validation(nameof(TopicTemplate), "No JSON agrupado todas as variáveis vão numa só mensagem: o tópico não pode usar {variable}.");
        }
        else if (!IsGrouped && VariableIds.Count > 1 && !TopicTemplate.Contains("{variable}", StringComparison.Ordinal))
        {
            yield return Error.Validation(nameof(TopicTemplate), "Com várias variáveis, use {variable} no tópico (ou o formato JSON agrupado) para que cada uma tenha o seu tópico.");
        }

        if (Qos is < 0 or > 2)
        {
            yield return Error.Validation(nameof(Qos), "O QoS deve ser 0, 1 ou 2.");
        }

        if (IntervalMs is < 100 or > 86_400_000)
        {
            yield return Error.Validation(nameof(IntervalMs), "O intervalo deve estar entre 100 ms e 86400000 ms.");
        }

        if (!Enum.IsDefined(Format) || !Enum.IsDefined(Trigger))
        {
            yield return Error.Validation(nameof(Format), "Formato ou modo de publicação inválido.");
        }

        if (Format == PublicationPayloadFormat.Template)
        {
            if (string.IsNullOrWhiteSpace(Template))
            {
                yield return Error.Validation(nameof(Template), "Informe o template do payload (ex.: {\"v\": {{value}}}).");
            }
            else if (Template.Length > MaxTemplateLength)
            {
                yield return Error.Validation(nameof(Template), $"O template deve ter no máximo {MaxTemplateLength} caracteres.");
            }
        }
    }
}

/// <summary>Dados de uma variável no momento da publicação.</summary>
public sealed record PublicationValue(
    string Device,
    string Variable,
    string? Group,
    string? Unit,
    VariableValue Value,
    DataQuality Quality,
    DateTimeOffset? Timestamp,
    double? Raw);

public static class PublicationTopic
{
    public static string Render(string template, string device, string variable, string? group)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template
            .Replace("{device}", MqttTopic.SanitizeLevel(device), StringComparison.Ordinal)
            .Replace("{variable}", MqttTopic.SanitizeLevel(variable), StringComparison.Ordinal)
            .Replace("{group}", MqttTopic.SanitizeLevel(group ?? "geral"), StringComparison.Ordinal)
            .Trim();
    }
}

/// <summary>Monta o payload das republicações. Determinístico (cultura invariante, UTC), fácil de testar.</summary>
public static class PublicationPayload
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions EscapeOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string ForValue(PublicationValue v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return ValueText(v.Value);
    }

    public static string ForJson(PublicationValue v)
    {
        ArgumentNullException.ThrowIfNull(v);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            WriteFields(writer, v, includeDevice: true);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>{"device": "...", "timestamp": "...", "values": {"Temperatura": {"value":..., "unit":..., "quality":...}}}.</summary>
    public static string ForGroup(IReadOnlyList<PublicationValue> values, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(values);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            var devices = values.Select(v => v.Device).Distinct(StringComparer.Ordinal).ToList();
            if (devices.Count == 1)
            {
                writer.WriteString("device", devices[0]);
            }

            writer.WriteString("timestamp", now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            writer.WriteStartObject("values");
            foreach (var v in values)
            {
                writer.WriteStartObject(devices.Count == 1 ? v.Variable : $"{v.Device}.{v.Variable}");
                WriteFields(writer, v, includeDevice: false, includeName: false);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Marcadores: {{value}} vira literal JSON (número, true/false, null ou texto entre aspas);
    /// {{device}}, {{variable}}, {{group}}, {{unit}}, {{quality}}, {{timestamp}} e {{raw}} viram texto
    /// já escapado para JSON (sem aspas: o template decide onde elas ficam).
    /// </summary>
    public static string ForTemplate(string template, PublicationValue v)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(v);
        return template
            .Replace("{{value}}", ValueJson(v.Value), StringComparison.Ordinal)
            .Replace("{{device}}", Escape(v.Device), StringComparison.Ordinal)
            .Replace("{{variable}}", Escape(v.Variable), StringComparison.Ordinal)
            .Replace("{{group}}", Escape(v.Group ?? string.Empty), StringComparison.Ordinal)
            .Replace("{{unit}}", Escape(v.Unit ?? string.Empty), StringComparison.Ordinal)
            .Replace("{{quality}}", QualityText(v.Quality), StringComparison.Ordinal)
            .Replace("{{timestamp}}", TimestampText(v.Timestamp), StringComparison.Ordinal)
            .Replace("{{raw}}", v.Raw is { } raw ? raw.ToString("R", CultureInfo.InvariantCulture) : "null", StringComparison.Ordinal);
    }

    public static string QualityText(DataQuality quality) => quality.ToString().ToUpperInvariant();

    public static string ValueText(VariableValue value) => value.Kind switch
    {
        ValueKind.Number => value.Number.ToString("R", CultureInfo.InvariantCulture),
        ValueKind.Boolean => value.Boolean ? "true" : "false",
        ValueKind.Text => value.Text ?? string.Empty,
        ValueKind.DateTime => value.DateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        _ => string.Empty,
    };

    private static void WriteFields(Utf8JsonWriter writer, PublicationValue v, bool includeDevice, bool includeName = true)
    {
        if (includeDevice)
        {
            writer.WriteString("device", v.Device);
        }

        if (includeName)
        {
            writer.WriteString("variable", v.Variable);
        }

        writer.WritePropertyName("value");
        WriteValue(writer, v.Value);
        if (!string.IsNullOrEmpty(v.Unit))
        {
            writer.WriteString("unit", v.Unit);
        }

        writer.WriteString("quality", QualityText(v.Quality));
        if (includeName)
        {
            writer.WriteString("timestamp", TimestampText(v.Timestamp));
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, VariableValue value)
    {
        switch (value.Kind)
        {
            case ValueKind.Number when double.IsFinite(value.Number):
                writer.WriteNumberValue(value.Number);
                break;
            case ValueKind.Boolean:
                writer.WriteBooleanValue(value.Boolean);
                break;
            case ValueKind.Text:
                writer.WriteStringValue(value.Text);
                break;
            case ValueKind.DateTime:
                writer.WriteStringValue(value.DateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static string ValueJson(VariableValue value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            WriteValue(writer, value);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string TimestampText(DateTimeOffset? timestamp) =>
        (timestamp ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string Escape(string text)
    {
        var json = JsonSerializer.Serialize(text, EscapeOptions);
        return json[1..^1];
    }
}
