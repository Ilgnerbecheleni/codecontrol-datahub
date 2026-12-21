using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;

namespace CodeControl.Runtime.Engine;

/// <summary>Valor final de uma leitura: engenharia + bruto + qualidade.</summary>
public readonly record struct ConvertedValue(VariableValue Value, double? Raw, DataQuality Quality, string? Error);

/// <summary>
/// Converte o valor bruto do driver para o tipo declarado e aplica a conversão de engenharia.
/// Valor incompatível com o tipo (ex.: 70000 num Int16) vira BAD, nunca exceção.
/// </summary>
public static class ValueConverter
{
    public static ConvertedValue Convert(Variable variable, DriverReadResult result)
    {
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Quality != DataQuality.Good || !result.RawValue.HasValue)
        {
            return new ConvertedValue(VariableValue.None, null, result.Quality == DataQuality.Good ? DataQuality.Bad : result.Quality, result.Error);
        }

        var raw = result.RawValue;
        switch (variable.DataType)
        {
            case DataType.Boolean:
                return raw.Kind switch
                {
                    ValueKind.Boolean => Good(raw, raw.Number),
                    ValueKind.Number => Good(VariableValue.FromBoolean(raw.Number != 0), raw.Number),
                    _ => Bad("Valor não é booleano."),
                };

            case DataType.String:
                return Good(VariableValue.FromText(raw.Kind == ValueKind.Text ? raw.Text ?? string.Empty : raw.ToString()), raw.AsDouble());

            case DataType.DateTime:
                return raw.Kind == ValueKind.DateTime ? Good(raw, null) : Bad("Valor não é data/hora.");
        }

        // Tipos numéricos
        if (raw.AsDouble() is not { } number || !double.IsFinite(number))
        {
            return Bad("Valor numérico inválido.");
        }

        var typed = CoerceToType(variable.DataType, number);
        if (typed is null)
        {
            return Bad($"Valor {number} fora da faixa do tipo {variable.DataType}.");
        }

        var engineering = EngineeringScaling.Apply(variable, typed.Value);
        return double.IsFinite(engineering)
            ? Good(VariableValue.FromNumber(engineering), typed.Value)
            : Bad("Conversão de engenharia produziu um valor inválido.");
    }

    /// <summary>
    /// Escrita: converte o valor de engenharia digitado pelo operador no valor bruto do tipo da variável.
    /// Retorna a mensagem de erro (em português) quando o valor não cabe no tipo.
    /// </summary>
    public static (VariableValue Raw, string? Error) ToRaw(Variable variable, VariableValue engineering)
    {
        ArgumentNullException.ThrowIfNull(variable);
        switch (variable.DataType)
        {
            case DataType.Boolean:
                return engineering.AsDouble() is { } b ? (VariableValue.FromBoolean(b != 0), null) : (VariableValue.None, "Informe verdadeiro ou falso.");
            case DataType.String:
                return engineering.Kind == ValueKind.Text ? (engineering, null) : (VariableValue.FromText(engineering.ToString()), null);
            case DataType.DateTime:
                return (VariableValue.None, "Escrita de data/hora não é suportada.");
        }

        if (engineering.AsDouble() is not { } number || !double.IsFinite(number))
        {
            return (VariableValue.None, "Informe um número válido.");
        }

        var raw = EngineeringScaling.Invert(variable, number);
        var typed = double.IsFinite(raw) ? CoerceToType(variable.DataType, raw) : null;
        return typed is { } value
            ? (VariableValue.FromNumber(value), null)
            : (VariableValue.None, $"O valor {number} resulta em {raw} bruto, fora da faixa do tipo {variable.DataType}.");
    }

    /// <summary>Ajusta o bruto ao tipo: inteiros são arredondados; fora da faixa retorna nulo.</summary>
    public static double? CoerceToType(DataType type, double value)
    {
        if (type is DataType.Float32)
        {
            return Math.Abs(value) > float.MaxValue ? null : (float)value;
        }

        if (type is DataType.Float64)
        {
            return value;
        }

        var rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        var (min, max) = type.Range();
        return rounded < min || rounded > max ? null : rounded;
    }

    private static ConvertedValue Good(VariableValue value, double? raw) => new(value, raw, DataQuality.Good, null);

    private static ConvertedValue Bad(string error) => new(VariableValue.None, null, DataQuality.Bad, error);
}
