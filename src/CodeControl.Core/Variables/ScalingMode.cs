namespace CodeControl.Core.Variables;

public enum ScalingMode
{
    /// <summary>Valor final = valor bruto.</summary>
    None,

    /// <summary>Valor final = (bruto × fator) + offset.</summary>
    FactorOffset,

    /// <summary>Interpolação linear entre faixa bruta e faixa de engenharia (ex.: 0..27648 → 0..100 %).</summary>
    Linear,
}
