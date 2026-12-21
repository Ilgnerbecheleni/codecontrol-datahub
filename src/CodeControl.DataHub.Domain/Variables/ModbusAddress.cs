using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Domain.Variables;

public enum ModbusFunction
{
    Coils = 1,
    DiscreteInputs = 2,
    HoldingRegisters = 3,
    InputRegisters = 4,
}

/// <summary>Ordem das palavras de 16 bits em tipos de 32 bits.</summary>
public enum WordOrder
{
    /// <summary>Palavra mais significativa primeiro (padrão Modbus).</summary>
    HighWordFirst,
    LowWordFirst,
}

public static class ModbusFunctionExtensions
{
    public static bool IsBitFunction(this ModbusFunction function) =>
        function is ModbusFunction.Coils or ModbusFunction.DiscreteInputs;

    public static bool IsWritable(this ModbusFunction function) =>
        function is ModbusFunction.Coils or ModbusFunction.HoldingRegisters;
}

/// <summary>
/// Endereço Modbus. <see cref="Offset"/> é relativo ao endereço inicial da conexão.
/// Se <see cref="Function"/> for nulo, vale a função padrão da conexão.
/// </summary>
public sealed record ModbusAddress : VariableAddress
{
    public const int MaxStringLength = 250;

    private ModbusAddress(int offset, ModbusFunction? function, int? stringLength, WordOrder wordOrder)
    {
        Offset = offset;
        Function = function;
        StringLength = stringLength;
        WordOrder = wordOrder;
    }

    public override ProtocolType Protocol => ProtocolType.ModbusTcp;

    public int Offset { get; }

    public ModbusFunction? Function { get; }

    /// <summary>Tamanho em caracteres, só para DataType.String (2 caracteres por registrador).</summary>
    public int? StringLength { get; }

    public WordOrder WordOrder { get; }

    public static Result<ModbusAddress> Create(
        int offset,
        ModbusFunction? function = null,
        int? stringLength = null,
        WordOrder wordOrder = WordOrder.HighWordFirst)
    {
        var errors = new List<Error>();
        if (offset is < 0 or > ushort.MaxValue)
        {
            errors.Add(Error.Validation("modbus.offset", $"O offset deve estar entre 0 e {ushort.MaxValue}."));
        }

        if (function is { } f && !Enum.IsDefined(f))
        {
            errors.Add(Error.Validation("modbus.function", "Função Modbus inválida."));
        }

        if (stringLength is < 1 or > MaxStringLength)
        {
            errors.Add(Error.Validation("modbus.stringLength", $"O tamanho da string deve estar entre 1 e {MaxStringLength}."));
        }

        return errors.Count == 0
            ? new ModbusAddress(offset, function, stringLength, wordOrder)
            : Result<ModbusAddress>.Failure(errors);
    }
}
