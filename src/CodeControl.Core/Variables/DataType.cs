namespace CodeControl.Core.Variables;

public enum DataType
{
    Boolean,
    Byte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64,
    String,
    DateTime,
}

public static class DataTypeExtensions
{
    public static bool IsNumeric(this DataType type) => type is
        DataType.Byte or DataType.Int16 or DataType.UInt16 or DataType.Int32 or DataType.UInt32 or
        DataType.Int64 or DataType.UInt64 or DataType.Float32 or DataType.Float64;

    public static bool IsInteger(this DataType type) => type.IsNumeric() && type is not (DataType.Float32 or DataType.Float64);

    /// <summary>Faixa representável pelo tipo bruto. Usada para saturar valores do simulador e validar limites.</summary>
    public static (double Min, double Max) Range(this DataType type) => type switch
    {
        DataType.Byte => (byte.MinValue, byte.MaxValue),
        DataType.Int16 => (short.MinValue, short.MaxValue),
        DataType.UInt16 => (ushort.MinValue, ushort.MaxValue),
        DataType.Int32 => (int.MinValue, int.MaxValue),
        DataType.UInt32 => (uint.MinValue, uint.MaxValue),
        DataType.Int64 => (long.MinValue, long.MaxValue),
        DataType.UInt64 => (ulong.MinValue, ulong.MaxValue),
        DataType.Float32 => (float.MinValue, float.MaxValue),
        DataType.Float64 => (double.MinValue, double.MaxValue),
        _ => (double.NaN, double.NaN),
    };
}
