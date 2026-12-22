using System.Buffers.Binary;
using CodeControl.Core.Modbus;

namespace CodeControl.Protocols.Modbus;

/// <summary>Códigos de função usados pelo DataHub.</summary>
public enum ModbusFunction : byte
{
    ReadCoils = 0x01,
    ReadDiscreteInputs = 0x02,
    ReadHoldingRegisters = 0x03,
    ReadInputRegisters = 0x04,
    WriteSingleCoil = 0x05,
    WriteSingleRegister = 0x06,
    WriteMultipleCoils = 0x0F,
    WriteMultipleRegisters = 0x10,
}

/// <summary>
/// Resposta de exceção do equipamento (ele recebeu o pedido e recusou). Não é perda de comunicação:
/// só as variáveis do pedido ficam BAD, o dispositivo continua conectado.
/// </summary>
public sealed class ModbusException(byte function, byte exceptionCode)
    : Exception($"O equipamento recusou a função {function:D2}: {Describe(exceptionCode)} (código {exceptionCode}).")
{
    public const byte IllegalFunction = 1;
    public const byte IllegalDataAddress = 2;
    public const byte IllegalDataValue = 3;

    public byte Function { get; } = function;

    public byte ExceptionCode { get; } = exceptionCode;

    public static string Describe(byte code) => code switch
    {
        1 => "função não suportada",
        2 => "endereço inexistente",
        3 => "valor ou quantidade inválida",
        4 => "falha interna do equipamento",
        5 => "pedido aceito, processamento demorado",
        6 => "equipamento ocupado",
        8 => "erro de paridade da memória",
        10 => "gateway sem caminho para o destino",
        11 => "gateway: o equipamento de destino não respondeu",
        _ => "exceção desconhecida",
    };
}

/// <summary>Montagem e leitura das PDUs (parte do quadro igual em TCP e RTU). Funções puras.</summary>
public static class ModbusPdu
{
    public static ModbusFunction ReadFunction(ModbusArea area) => area switch
    {
        ModbusArea.Coil => ModbusFunction.ReadCoils,
        ModbusArea.DiscreteInput => ModbusFunction.ReadDiscreteInputs,
        ModbusArea.HoldingRegister => ModbusFunction.ReadHoldingRegisters,
        _ => ModbusFunction.ReadInputRegisters,
    };

    public static byte[] Read(ModbusFunction function, ushort start, ushort count)
    {
        var pdu = new byte[5];
        pdu[0] = (byte)function;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), start);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), count);
        return pdu;
    }

    public static byte[] WriteSingleCoil(ushort address, bool value)
    {
        var pdu = new byte[5];
        pdu[0] = (byte)ModbusFunction.WriteSingleCoil;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), value ? (ushort)0xFF00 : (ushort)0x0000);
        return pdu;
    }

    public static byte[] WriteSingleRegister(ushort address, ushort value)
    {
        var pdu = new byte[5];
        pdu[0] = (byte)ModbusFunction.WriteSingleRegister;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), value);
        return pdu;
    }

    public static byte[] WriteMultipleRegisters(ushort address, ReadOnlySpan<ushort> values)
    {
        if (values.Length is < 1 or > 123)
        {
            throw new ArgumentOutOfRangeException(nameof(values), "A escrita múltipla aceita de 1 a 123 registradores.");
        }

        var pdu = new byte[6 + (values.Length * 2)];
        pdu[0] = (byte)ModbusFunction.WriteMultipleRegisters;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)values.Length);
        pdu[5] = (byte)(values.Length * 2);
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + (i * 2)), values[i]);
        }

        return pdu;
    }

    /// <summary>Lança <see cref="ModbusException"/> para respostas de exceção e <see cref="InvalidDataException"/> para respostas malformadas.</summary>
    public static void EnsureSuccess(ReadOnlySpan<byte> request, ReadOnlySpan<byte> response)
    {
        if (response.Length < 2)
        {
            throw new InvalidDataException("Resposta Modbus vazia ou truncada.");
        }

        if (response[0] == (request[0] | 0x80))
        {
            throw new ModbusException(request[0], response[1]);
        }

        if (response[0] != request[0])
        {
            throw new InvalidDataException($"Resposta com função {response[0]:D2}, esperada {request[0]:D2}.");
        }
    }

    public static ushort[] ParseRegisters(ReadOnlySpan<byte> request, ReadOnlySpan<byte> response, int count)
    {
        EnsureSuccess(request, response);
        if (response.Length < 2 || response[1] != count * 2 || response.Length < 2 + (count * 2))
        {
            throw new InvalidDataException($"Resposta com {Math.Max(0, response.Length - 2)} bytes de dados; esperados {count * 2}.");
        }

        var registers = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            registers[i] = BinaryPrimitives.ReadUInt16BigEndian(response[(2 + (i * 2))..]);
        }

        return registers;
    }

    public static bool[] ParseBits(ReadOnlySpan<byte> request, ReadOnlySpan<byte> response, int count)
    {
        EnsureSuccess(request, response);
        var bytes = (count + 7) / 8;
        if (response.Length < 2 || response[1] != bytes || response.Length < 2 + bytes)
        {
            throw new InvalidDataException($"Resposta com {Math.Max(0, response.Length - 2)} bytes de bits; esperados {bytes}.");
        }

        var bits = new bool[count];
        for (var i = 0; i < count; i++)
        {
            bits[i] = (response[2 + (i / 8)] & (1 << (i % 8))) != 0;
        }

        return bits;
    }

    /// <summary>Respostas de escrita ecoam endereço e valor/quantidade: confere para detectar respostas trocadas.</summary>
    public static void EnsureWriteEcho(ReadOnlySpan<byte> request, ReadOnlySpan<byte> response)
    {
        EnsureSuccess(request, response);
        if (response.Length < 5 || !response[..5].SequenceEqual(request[..5]))
        {
            throw new InvalidDataException("A confirmação da escrita não corresponde ao pedido.");
        }
    }
}
