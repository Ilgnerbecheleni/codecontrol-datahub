using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.Historian;

/// <summary>Registro de histórico como guardado no buffer.db (formato estável e independente do .NET).</summary>
public sealed record HistoryPayload(
    [property: JsonPropertyName("v")] Guid VariableId,
    [property: JsonPropertyName("t")] long TimestampMs,
    [property: JsonPropertyName("n")] double? Numeric,
    [property: JsonPropertyName("i")] long? Integer,
    [property: JsonPropertyName("b")] bool? Boolean,
    [property: JsonPropertyName("s")] string? Text,
    [property: JsonPropertyName("q")] string Quality)
{
    public static HistoryPayload From(HistoryRecord record, DataType type)
    {
        var c = HistoryColumns.From(type, record.Value);
        return new HistoryPayload(record.VariableId, record.Timestamp.ToUnixTimeMilliseconds(), c.Numeric, c.Integer, c.Boolean, c.Text, QualityText.Of(record.Quality));
    }

    public DateTimeOffset Timestamp => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs);
}

/// <summary>Linha de tabela personalizada (modelo B) no buffer.db: colunas pelo nome, para sobreviver a mudanças de cadastro.</summary>
public sealed record RowPayload(
    [property: JsonPropertyName("t")] long TimestampMs,
    [property: JsonPropertyName("c")] Dictionary<string, JsonElement> Columns)
{
    public DateTimeOffset Timestamp => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs);
}

/// <summary>Linha montada pelo gravador, antes de ir para o banco local ou para o buffer.</summary>
public sealed record TableRow(Guid RecordId, DateTimeOffset Timestamp, IReadOnlyDictionary<string, object?> Values)
{
    public RowPayload ToPayload() => new(
        Timestamp.ToUnixTimeMilliseconds(),
        Values.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value, PayloadJson.Options)));

    /// <summary>Valor da coluna como tipo .NET, a partir de uma leitura (null = sem leitura utilizável).</summary>
    public static object? ValueOf(VariableValue value, External.ColumnKind kind) => kind switch
    {
        _ when !value.HasValue => null,
        External.ColumnKind.Boolean => value.Kind == ValueKind.Boolean ? value.Boolean : value.AsDouble() is { } d ? d != 0 : null,
        External.ColumnKind.Integer => value.AsDouble() is { } d && double.IsFinite(d) ? (long)Math.Round(d) : null,
        External.ColumnKind.Real => value.AsDouble() is { } d && double.IsFinite(d) ? d : null,
        _ => value.Kind == ValueKind.Text ? value.Text : value.ToString(),
    };
}

public static class PayloadJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
