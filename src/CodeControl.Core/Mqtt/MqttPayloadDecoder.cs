using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.Core.Mqtt;

/// <summary>
/// Payload recebido, interpretado uma única vez: o texto UTF-8 e, se for JSON válido, o documento.
/// Várias variáveis do mesmo tópico leem campos do mesmo <see cref="MqttPayload"/> (seção 13: processar
/// cada mensagem JSON uma única vez e distribuir os resultados).
/// </summary>
public sealed class MqttPayload : IDisposable
{
    private readonly JsonDocument? _document;

    private MqttPayload(string text, JsonDocument? document, string? jsonError)
    {
        Text = text;
        _document = document;
        JsonError = jsonError;
    }

    public string Text { get; }

    public bool IsJson => _document is not null;

    /// <summary>Motivo de o payload não ser JSON (quando não é).</summary>
    public string? JsonError { get; }

    public JsonElement? Root => _document?.RootElement;

    public static MqttPayload Parse(ReadOnlySpan<byte> utf8)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            return new MqttPayload(Convert.ToHexString(utf8), null, "Payload binário (não é texto UTF-8).");
        }

        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length > 0 && (trimmed[0] is '{' or '[' or '"' or '-' or 't' or 'f' or 'n' || char.IsAsciiDigit(trimmed[0])))
        {
            try
            {
                return new MqttPayload(text, JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 }), null);
            }
            catch (JsonException ex)
            {
                return new MqttPayload(text, null, $"JSON inválido: {ex.Message}");
            }
        }

        return new MqttPayload(text, null, "O payload não é JSON.");
    }

    public static MqttPayload Parse(string text) => Parse(Encoding.UTF8.GetBytes(text ?? string.Empty));

    public void Dispose() => _document?.Dispose();
}

/// <summary>Resultado da extração de um valor de um payload.</summary>
/// <param name="Missing">O campo não existe na mensagem (ver <see cref="MqttVariableSettings.IgnoreMissingField"/>).</param>
public readonly record struct MqttExtraction(VariableValue Value, string? Error, bool Missing = false, DateTimeOffset? SourceTimestamp = null)
{
    public bool Success => Error is null;
}

/// <summary>Converte o conteúdo de uma mensagem MQTT no valor bruto de uma variável.</summary>
public static class MqttPayloadDecoder
{
    public static MqttExtraction Extract(MqttPayload payload, MqttVariableSettings settings, DataType type)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(settings);
        var path = settings.ValuePath;
        DateTimeOffset? timestamp = null;
        if (settings.TimestampJsonPath is { } tsPath)
        {
            if (payload.Root is not { } tsRoot || !tsPath.TryEvaluate(tsRoot, out var tsElement))
            {
                return new MqttExtraction(VariableValue.None, $"Campo de timestamp {tsPath} ausente na mensagem.", true);
            }

            if (!TryReadTimestamp(tsElement, out var ts))
            {
                return new MqttExtraction(VariableValue.None, $"Timestamp inválido em {tsPath}: {Shorten(tsElement.GetRawText())}.");
            }

            timestamp = ts;
        }

        if (path.IsRoot)
        {
            // Mensagem simples ("75.6", "true", "LIGADO") ou JSON escalar.
            var result = payload.Root is { } root ? FromElement(root, type) : FromText(payload.Text.Trim(), type);
            return result with { SourceTimestamp = timestamp };
        }

        if (payload.Root is not { } json)
        {
            return new MqttExtraction(VariableValue.None, payload.JsonError ?? "O payload não é JSON.");
        }

        if (!path.TryEvaluate(json, out var element))
        {
            return new MqttExtraction(VariableValue.None, $"Campo {path} ausente na mensagem.", true);
        }

        return FromElement(element, type) with { SourceTimestamp = timestamp };
    }

    public static MqttExtraction FromElement(JsonElement element, DataType type)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return new MqttExtraction(VariableValue.None, "O campo veio nulo na mensagem.", true);
            case JsonValueKind.String:
                return FromText(element.GetString() ?? string.Empty, type);
            case JsonValueKind.True or JsonValueKind.False:
                var b = element.GetBoolean();
                return type switch
                {
                    DataType.Boolean => Ok(VariableValue.FromBoolean(b)),
                    DataType.String => Ok(VariableValue.FromText(b ? "true" : "false")),
                    _ when type.IsNumeric() => Ok(VariableValue.FromNumber(b ? 1 : 0)),
                    _ => Fail($"Booleano não pode ser convertido para {type}."),
                };
            case JsonValueKind.Number:
                var n = element.GetDouble();
                return type switch
                {
                    DataType.Boolean => Ok(VariableValue.FromBoolean(n != 0)),
                    DataType.String => Ok(VariableValue.FromText(element.GetRawText())),
                    DataType.DateTime => FromEpoch(n),
                    _ => Ok(VariableValue.FromNumber(n)),
                };
            default:
                // Objeto ou array: só faz sentido como texto (JSON bruto).
                return type == DataType.String
                    ? Ok(VariableValue.FromText(element.GetRawText()))
                    : Fail($"O campo é um {(element.ValueKind == JsonValueKind.Array ? "array" : "objeto")} JSON; aponte o caminho para um valor.");
        }
    }

    public static MqttExtraction FromText(string text, DataType type)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (type == DataType.String)
        {
            return Ok(VariableValue.FromText(text));
        }

        var t = text.Trim();
        if (type == DataType.Boolean)
        {
            return t.ToUpperInvariant() switch
            {
                "TRUE" or "1" or "ON" or "LIGADO" or "SIM" or "YES" => Ok(VariableValue.FromBoolean(true)),
                "FALSE" or "0" or "OFF" or "DESLIGADO" or "NAO" or "NÃO" or "NO" => Ok(VariableValue.FromBoolean(false)),
                _ => Fail($"\"{Shorten(t)}\" não é um booleano reconhecido (true/false, 1/0, ON/OFF)."),
            };
        }

        if (type == DataType.DateTime)
        {
            return DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? Ok(VariableValue.FromDateTime(date))
                : double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch) ? FromEpoch(epoch) : Fail($"\"{Shorten(t)}\" não é uma data reconhecida.");
        }

        if (TryParseNumber(t, out var number))
        {
            return Ok(VariableValue.FromNumber(number));
        }

        return t.ToUpperInvariant() switch
        {
            "TRUE" or "ON" => Ok(VariableValue.FromNumber(1)),
            "FALSE" or "OFF" => Ok(VariableValue.FromNumber(0)),
            _ => Fail($"\"{Shorten(t)}\" não é um número."),
        };
    }

    /// <summary>Número em formato invariante ("75.6"); aceita vírgula decimal ("75,6") quando não há ponto.</summary>
    public static bool TryParseNumber(string text, out double value)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return !text.Contains('.', StringComparison.Ordinal) && text.Count(c => c == ',') == 1 &&
               double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryReadTimestamp(JsonElement element, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var epoch))
        {
            var extraction = FromEpoch(epoch);
            timestamp = extraction.Value.DateTime;
            return extraction.Success;
        }

        return element.ValueKind == JsonValueKind.String &&
               DateTimeOffset.TryParse(element.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out timestamp);
    }

    /// <summary>Época Unix: acima de 10^11 é tratada como milissegundos, senão segundos.</summary>
    private static MqttExtraction FromEpoch(double epoch)
    {
        if (!double.IsFinite(epoch) || epoch < 0 || epoch > 253_402_300_799_000)
        {
            return Fail("Época Unix fora da faixa.");
        }

        var ms = epoch > 100_000_000_000 ? epoch : epoch * 1000;
        return Ok(VariableValue.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds((long)ms)));
    }

    private static MqttExtraction Ok(VariableValue value) => new(value, null);

    private static MqttExtraction Fail(string error) => new(VariableValue.None, error);

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";
}
