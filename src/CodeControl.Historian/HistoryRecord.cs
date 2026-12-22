using System.Globalization;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.Historian;

/// <summary>Um registro de histórico (modelo A). <see cref="RecordId"/> é único e garante gravação idempotente nos destinos.</summary>
public readonly record struct HistoryRecord(Guid RecordId, Guid VariableId, DateTimeOffset Timestamp, VariableValue Value, DataQuality Quality);

/// <summary>Valor separado nas colunas tipadas do histórico, preservando o tipo original (seção 17).</summary>
public readonly record struct HistoryColumns(double? Numeric, long? Integer, bool? Boolean, string? Text)
{
    public const int MaxTextLength = 1024;

    public static HistoryColumns From(DataType type, VariableValue value) => value.Kind switch
    {
        ValueKind.Boolean => new(null, null, value.Boolean, null),
        ValueKind.Number when type.IsInteger() && double.IsFinite(value.Number) && Math.Floor(value.Number) == value.Number
                              && value.Number >= long.MinValue && value.Number <= long.MaxValue => new(null, (long)value.Number, null, null),
        ValueKind.Number => new(value.Number, null, null, null),
        ValueKind.Text => new(null, null, null, Truncate(value.Text)),
        ValueKind.DateTime => new(null, null, null, value.DateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
        _ => default,
    };

    /// <summary>Reconstrói o valor (buffer offline e consultas).</summary>
    public VariableValue ToValue(DataType type)
    {
        if (Boolean is { } b)
        {
            return VariableValue.FromBoolean(b);
        }

        if (Integer is { } i)
        {
            return VariableValue.FromNumber(i);
        }

        if (Numeric is { } n)
        {
            return VariableValue.FromNumber(n);
        }

        if (Text is { } t)
        {
            return type == DataType.DateTime && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
                ? VariableValue.FromDateTime(date)
                : VariableValue.FromText(t);
        }

        return VariableValue.None;
    }

    private static string? Truncate(string? text) => text is { Length: > MaxTextLength } ? text[..MaxTextLength] : text;
}

public static class QualityText
{
    /// <summary>Texto gravado nas colunas de qualidade dos bancos externos e das tabelas personalizadas.</summary>
    public static string Of(DataQuality quality) => quality switch
    {
        DataQuality.Good => "GOOD",
        DataQuality.Bad => "BAD",
        DataQuality.Uncertain => "UNCERTAIN",
        DataQuality.Stale => "STALE",
        DataQuality.Disconnected => "DISCONNECTED",
        DataQuality.Disabled => "DISABLED",
        _ => "WAITING",
    };

    /// <summary>Coluna de tabela personalizada preenchida com o último valor válido dentro da idade máxima.</summary>
    public const string LastValid = "LAST_VALID";

    /// <summary>Coluna de tabela personalizada sem leitura utilizável: valor nulo.</summary>
    public const string Missing = "MISSING";
}
