using System.Buffers.Binary;
using System.Text;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;

/// <summary>
/// Converte registradores Modbus (big-endian dentro de cada registrador, como no protocolo)
/// para valores tipados e vice-versa. Funções puras, testadas sem rede.
/// </summary>
public static class ModbusValueCodec
{
    public static ReadingValue DecodeRegisters(ReadOnlySpan<byte> data, DataType type, WordOrder order, int? stringLength)
    {
        return type switch
        {
            DataType.Bool => ReadingValue.FromBool(BinaryPrimitives.ReadUInt16BigEndian(data) != 0),
            DataType.Int16 => ReadingValue.FromNumber(BinaryPrimitives.ReadInt16BigEndian(data)),
            DataType.UInt16 => ReadingValue.FromNumber(BinaryPrimitives.ReadUInt16BigEndian(data)),
            DataType.Int32 => ReadingValue.FromNumber(BinaryPrimitives.ReadInt32BigEndian(Words(data, order))),
            DataType.Float32 => ReadingValue.FromNumber(BinaryPrimitives.ReadSingleBigEndian(Words(data, order))),
            DataType.String => ReadingValue.FromText(
                Encoding.ASCII.GetString(data[..Math.Min(stringLength ?? data.Length, data.Length)]).TrimEnd('\0', ' ')),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };
    }

    /// <summary>Bits vêm empacotados: o bit 0 é o menos significativo do primeiro byte.</summary>
    public static bool DecodeBit(ReadOnlySpan<byte> packed, int index) => ((packed[index / 8] >> (index % 8)) & 1) == 1;

    /// <summary>
    /// Converte um valor de engenharia para registradores: aplica a escala inversa,
    /// arredonda para inteiros e checa a faixa do tipo.
    /// </summary>
    public static Result<byte[]> EncodeRegisters(ReadingValue value, VariableSnapshot variable)
    {
        ArgumentNullException.ThrowIfNull(variable);
        var address = (ModbusAddress)variable.Address;
        var type = variable.DataType;

        if (type == DataType.String)
        {
            if (value.Kind != ValueKind.Text)
            {
                return WrongKind(variable, "texto");
            }

            var length = address.StringLength ?? 0;
            if (value.Text!.Length > length || !Ascii.IsValid(value.Text))
            {
                return Error.Validation("write.value", $"Texto deve ser ASCII com até {length} caracteres.");
            }

            var bytes = new byte[type.RegisterCount(length) * 2];
            Encoding.ASCII.GetBytes(value.Text, bytes);
            return bytes;
        }

        if (type == DataType.Bool)
        {
            return value.Kind == ValueKind.Bool
                ? new byte[] { 0, value.Bool!.Value ? (byte)1 : (byte)0 }
                : WrongKind(variable, "booleano");
        }

        if (value.Kind != ValueKind.Number || !double.IsFinite(value.Number!.Value))
        {
            return WrongKind(variable, "número");
        }

        var raw = variable.Scaling.Reverse(value.Number.Value);
        var buffer = new byte[type.RegisterCount() * 2];
        switch (type)
        {
            case DataType.Int16:
                if (!InRange(raw, short.MinValue, short.MaxValue, out var i16))
                {
                    return OutOfRange(variable, raw);
                }

                BinaryPrimitives.WriteInt16BigEndian(buffer, (short)i16);
                return buffer;
            case DataType.UInt16:
                if (!InRange(raw, ushort.MinValue, ushort.MaxValue, out var u16))
                {
                    return OutOfRange(variable, raw);
                }

                BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)u16);
                return buffer;
            case DataType.Int32:
                if (!InRange(raw, int.MinValue, int.MaxValue, out var i32))
                {
                    return OutOfRange(variable, raw);
                }

                BinaryPrimitives.WriteInt32BigEndian(buffer, (int)i32);
                return Words(buffer, address.WordOrder).ToArray();
            case DataType.Float32:
                BinaryPrimitives.WriteSingleBigEndian(buffer, (float)raw);
                return Words(buffer, address.WordOrder).ToArray();
            default:
                throw new ArgumentOutOfRangeException(nameof(variable), type, null);
        }
    }

    /// <summary>Reordena as duas palavras de 16 bits quando a palavra baixa vem primeiro.</summary>
    private static ReadOnlySpan<byte> Words(ReadOnlySpan<byte> data, WordOrder order) =>
        order == WordOrder.HighWordFirst ? data[..4] : (byte[])[data[2], data[3], data[0], data[1]];

    private static bool InRange(double raw, double min, double max, out long rounded)
    {
        var r = Math.Round(raw, MidpointRounding.AwayFromZero);
        rounded = (long)r;
        return r >= min && r <= max;
    }

    private static Error WrongKind(VariableSnapshot v, string expected) =>
        Error.Validation("write.value", $"A variável '{v.Name}' ({v.DataType}) espera um valor {expected}.");

    private static Error OutOfRange(VariableSnapshot v, double raw) =>
        Error.Validation("write.value", $"Valor bruto {raw} fora da faixa de {v.DataType} para '{v.Name}'.");
}
