namespace CodeControl.DataHub.Domain.Readings;

public enum ValueKind
{
    None,
    Bool,
    Number,
    Text,
}

/// <summary>
/// Valor de uma leitura. Um tipo fechado em vez de <c>object</c>: o compilador e o banco
/// sabem exatamente o que pode vir (bool, número já escalado ou texto).
/// </summary>
public readonly record struct ReadingValue
{
    private ReadingValue(ValueKind kind, bool? boolean, double? number, string? text)
    {
        Kind = kind;
        Bool = boolean;
        Number = number;
        Text = text;
    }

    public static ReadingValue None { get; } = new(ValueKind.None, null, null, null);

    public ValueKind Kind { get; }

    public bool? Bool { get; }

    public double? Number { get; }

    public string? Text { get; }

    public static ReadingValue FromBool(bool value) => new(ValueKind.Bool, value, null, null);

    public static ReadingValue FromNumber(double value) => new(ValueKind.Number, null, value, null);

    public static ReadingValue FromText(string value) => new(ValueKind.Text, null, null, value);

    public override string ToString() => Kind switch
    {
        ValueKind.Bool => Bool!.Value.ToString(),
        ValueKind.Number => Number!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ValueKind.Text => Text!,
        _ => string.Empty,
    };
}
