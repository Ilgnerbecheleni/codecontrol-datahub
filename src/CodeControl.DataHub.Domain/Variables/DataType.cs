namespace CodeControl.DataHub.Domain.Variables;

public enum DataType
{
    Bool,
    Int16,
    UInt16,
    Int32,
    Float32,
    String,
}

public static class DataTypeExtensions
{
    public static bool IsNumeric(this DataType type) =>
        type is DataType.Int16 or DataType.UInt16 or DataType.Int32 or DataType.Float32;

    /// <summary>Quantos registradores Modbus de 16 bits o tipo ocupa.</summary>
    public static int RegisterCount(this DataType type, int? stringLength = null) => type switch
    {
        DataType.Bool or DataType.Int16 or DataType.UInt16 => 1,
        DataType.Int32 or DataType.Float32 => 2,
        DataType.String => ((stringLength ?? 0) + 1) / 2,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };
}
