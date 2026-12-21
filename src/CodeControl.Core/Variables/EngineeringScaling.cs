namespace CodeControl.Core.Variables;

/// <summary>
/// Conversão de engenharia. Função pura: sem estado e sem I/O, fácil de testar.
/// Em TypeScript seria um módulo com funções exportadas; em C# usamos uma classe estática.
/// </summary>
public static class EngineeringScaling
{
    public static double Apply(Variable variable, double raw)
    {
        ArgumentNullException.ThrowIfNull(variable);
        return variable.ScalingMode switch
        {
            ScalingMode.FactorOffset => ApplyFactorOffset(raw, variable.Factor, variable.Offset),
            ScalingMode.Linear => ApplyLinear(raw, variable.RawMin, variable.RawMax, variable.EngineeringMin, variable.EngineeringMax),
            _ => raw,
        };
    }

    /// <summary>Operação inversa (engenharia → bruto), usada na escrita.</summary>
    public static double Invert(Variable variable, double engineering)
    {
        ArgumentNullException.ThrowIfNull(variable);
        return variable.ScalingMode switch
        {
            ScalingMode.FactorOffset => (engineering - variable.Offset) / variable.Factor,
            ScalingMode.Linear => ApplyLinear(engineering, variable.EngineeringMin, variable.EngineeringMax, variable.RawMin, variable.RawMax),
            _ => engineering,
        };
    }

    /// <summary>ValorFinal = (ValorBruto × Fator) + Offset.</summary>
    public static double ApplyFactorOffset(double raw, double factor, double offset) => (raw * factor) + offset;

    /// <summary>
    /// Escala linear: mapeia [rawMin, rawMax] em [engMin, engMax]. Não satura: um valor fora da
    /// faixa bruta continua proporcional, para que o operador veja o problema em vez de um valor "achatado".
    /// </summary>
    public static double ApplyLinear(double raw, double rawMin, double rawMax, double engMin, double engMax)
    {
        var span = rawMax - rawMin;
        if (span == 0)
        {
            throw new ArgumentException("A faixa bruta não pode ter mínimo igual ao máximo.", nameof(rawMax));
        }

        return engMin + ((raw - rawMin) * (engMax - engMin) / span);
    }
}
