using System.Buffers.Binary;
using System.Text;
using CodeControl.Core.Modbus;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.Protocols.Modbus;

/// <summary>
/// Conversão entre registradores de 16 bits e os tipos do DataHub, respeitando a ordem de bytes.
/// Funções puras (sem I/O), testadas com os exemplos da documentação dos fabricantes.
/// </summary>
/// <remarks>
/// Regra única para qualquer tamanho: "CD" na frente (CDAB, DCBA) = palavras invertidas;
/// "BA" na frente de cada par (BADC, DCBA) = bytes invertidos dentro de cada registrador.
/// </remarks>
public static class ModbusCodec
{
    private static readonly Encoding Text = Encoding.Latin1;

    public static bool SwapsWords(ModbusByteOrder order) => order is ModbusByteOrder.CDAB or ModbusByteOrder.DCBA;

    public static bool SwapsBytes(ModbusByteOrder order) => order is ModbusByteOrder.BADC or ModbusByteOrder.DCBA;

    /// <summary>Decodifica o valor bruto de uma variável a partir dos registradores que ela ocupa.</summary>
    public static VariableValue Decode(ModbusAddress address, DataType type, ReadOnlySpan<ushort> registers, ModbusByteOrder order)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Bit is { } bit)
        {
            return VariableValue.FromBoolean(((registers[0] >> bit) & 1) == 1);
        }

        switch (type)
        {
            case DataType.Boolean:
                return VariableValue.FromBoolean(registers[0] != 0);
            case DataType.Byte:
                return VariableValue.FromNumber(SwapsBytes(order) ? registers[0] >> 8 : registers[0] & 0xFF);
            case DataType.String:
                return VariableValue.FromText(DecodeString(registers, order));
        }

        Span<byte> bytes = stackalloc byte[8];
        var size = registers.Length * 2;
        ToBigEndianBytes(registers, order, bytes[..size]);
        return type switch
        {
            DataType.Int16 => VariableValue.FromNumber(BinaryPrimitives.ReadInt16BigEndian(bytes)),
            DataType.UInt16 => VariableValue.FromNumber(BinaryPrimitives.ReadUInt16BigEndian(bytes)),
            DataType.Int32 => VariableValue.FromNumber(BinaryPrimitives.ReadInt32BigEndian(bytes)),
            DataType.UInt32 => VariableValue.FromNumber(BinaryPrimitives.ReadUInt32BigEndian(bytes)),
            DataType.Float32 => FromFloat(BinaryPrimitives.ReadSingleBigEndian(bytes)),
            DataType.Int64 => VariableValue.FromNumber(BinaryPrimitives.ReadInt64BigEndian(bytes)),
            DataType.UInt64 => VariableValue.FromNumber(BinaryPrimitives.ReadUInt64BigEndian(bytes)),
            DataType.Float64 => FromFloat(BinaryPrimitives.ReadDoubleBigEndian(bytes)),
            _ => throw new NotSupportedException($"Tipo {type} não é suportado no Modbus."),
        };
    }

    /// <summary>Codifica um valor bruto (já convertido de engenharia para bruto) nos registradores da variável.</summary>
    public static ushort[] Encode(ModbusAddress address, DataType type, VariableValue raw, ModbusByteOrder order)
    {
        ArgumentNullException.ThrowIfNull(address);
        var count = address.RegisterCount(type);
        if (type == DataType.String)
        {
            return EncodeString(raw.Text ?? string.Empty, count, order);
        }

        if (raw.AsDouble() is not { } number)
        {
            throw new ArgumentException("Valor numérico esperado.", nameof(raw));
        }

        if (type == DataType.Boolean)
        {
            return [number != 0 ? (ushort)1 : (ushort)0];
        }

        if (type == DataType.Byte)
        {
            var b = (ushort)(byte)number;
            return [SwapsBytes(order) ? (ushort)(b << 8) : b];
        }

        Span<byte> bytes = stackalloc byte[8];
        switch (type)
        {
            case DataType.Int16: BinaryPrimitives.WriteInt16BigEndian(bytes, (short)number); break;
            case DataType.UInt16: BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)number); break;
            case DataType.Int32: BinaryPrimitives.WriteInt32BigEndian(bytes, (int)number); break;
            case DataType.UInt32: BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)number); break;
            case DataType.Float32: BinaryPrimitives.WriteSingleBigEndian(bytes, (float)number); break;
            case DataType.Int64: BinaryPrimitives.WriteInt64BigEndian(bytes, (long)number); break;
            case DataType.UInt64: BinaryPrimitives.WriteUInt64BigEndian(bytes, (ulong)number); break;
            case DataType.Float64: BinaryPrimitives.WriteDoubleBigEndian(bytes, number); break;
            default: throw new NotSupportedException($"Tipo {type} não é suportado no Modbus.");
        }

        var registers = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            registers[i] = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i * 2)..]);
        }

        // A ordem é uma permutação que se desfaz aplicando-a de novo (inverter palavras/bytes duas vezes).
        ApplyOrder(registers, order);
        return registers;
    }

    private static void ToBigEndianBytes(ReadOnlySpan<ushort> registers, ModbusByteOrder order, Span<byte> destination)
    {
        Span<ushort> words = stackalloc ushort[registers.Length];
        registers.CopyTo(words);
        ApplyOrder(words, order);
        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(destination[(i * 2)..], words[i]);
        }
    }

    private static void ApplyOrder(Span<ushort> words, ModbusByteOrder order)
    {
        if (SwapsWords(order))
        {
            words.Reverse();
        }

        if (SwapsBytes(order))
        {
            for (var i = 0; i < words.Length; i++)
            {
                words[i] = BinaryPrimitives.ReverseEndianness(words[i]);
            }
        }
    }

    private static string DecodeString(ReadOnlySpan<ushort> registers, ModbusByteOrder order)
    {
        var bytes = new byte[registers.Length * 2];
        var swap = SwapsBytes(order);
        for (var i = 0; i < registers.Length; i++)
        {
            var word = swap ? BinaryPrimitives.ReverseEndianness(registers[i]) : registers[i];
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), word);
        }

        var end = Array.IndexOf(bytes, (byte)0);
        return Text.GetString(bytes, 0, end < 0 ? bytes.Length : end).TrimEnd(' ');
    }

    private static ushort[] EncodeString(string value, int registerCount, ModbusByteOrder order)
    {
        var bytes = new byte[registerCount * 2];
        var encoded = Text.GetBytes(value);
        if (encoded.Length > bytes.Length)
        {
            throw new ArgumentException($"O texto tem {encoded.Length} caracteres; cabem {bytes.Length}.", nameof(value));
        }

        encoded.CopyTo(bytes, 0);
        var registers = new ushort[registerCount];
        var swap = SwapsBytes(order);
        for (var i = 0; i < registerCount; i++)
        {
            var word = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i * 2));
            registers[i] = swap ? BinaryPrimitives.ReverseEndianness(word) : word;
        }

        return registers;
    }

    private static VariableValue FromFloat(double value) => VariableValue.FromNumber(value);
}
