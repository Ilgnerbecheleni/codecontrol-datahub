using System.Globalization;

namespace CodeControl.Core.Values;

public enum ValueKind
{
    None,
    Boolean,
    Number,
    Text,
    DateTime,
}

/// <summary>
/// Valor de uma variável. Um tipo fechado em vez de <c>object</c>: o compilador sabe o que pode vir
/// e evitamos boxing a cada leitura (é um <c>record struct</c>, alocado na pilha).
/// </summary>
public readonly record struct VariableValue
{
    private VariableValue(ValueKind kind, double number, bool boolean, string? text, DateTimeOffset dateTime)
    {
        Kind = kind;
        Number = number;
        Boolean = boolean;
        Text = text;
        DateTime = dateTime;
    }

    public static VariableValue None { get; }

    public ValueKind Kind { get; }

    public double Number { get; }

    public bool Boolean { get; }

    public string? Text { get; }

    public DateTimeOffset DateTime { get; }

    public bool HasValue => Kind != ValueKind.None;

    public static VariableValue FromNumber(double value) => new(ValueKind.Number, value, false, null, default);

    public static VariableValue FromBoolean(bool value) => new(ValueKind.Boolean, value ? 1 : 0, value, null, default);

    public static VariableValue FromText(string value) => new(ValueKind.Text, double.NaN, false, value, default);

    public static VariableValue FromDateTime(DateTimeOffset value) => new(ValueKind.DateTime, double.NaN, false, null, value);

    /// <summary>Representação numérica quando existir (booleano vira 0/1), usada em gráficos e estatísticas.</summary>
    public double? AsDouble() => Kind is ValueKind.Number or ValueKind.Boolean ? Number : null;

    public string Format(int decimals, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        return Kind switch
        {
            ValueKind.Number => Number.ToString("N" + Math.Clamp(decimals, 0, 10), culture),
            ValueKind.Boolean => Boolean ? "Verdadeiro" : "Falso",
            ValueKind.Text => Text ?? string.Empty,
            ValueKind.DateTime => DateTime.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", culture),
            _ => "—",
        };
    }

    public override string ToString() => Format(4, CultureInfo.InvariantCulture);
}
