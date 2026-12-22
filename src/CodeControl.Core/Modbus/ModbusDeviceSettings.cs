using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Common;
using CodeControl.Core.Devices;

namespace CodeControl.Core.Modbus;

public enum SerialParity
{
    None,
    Even,
    Odd,
}

public enum SerialStopBits
{
    One,
    Two,
}

/// <summary>
/// Configuração de comunicação Modbus, guardada em <c>Device.ConnectionSettingsJson</c>.
/// Um único formato para TCP e RTU: cada protocolo usa os campos que lhe dizem respeito.
/// </summary>
public sealed record ModbusDeviceSettings
{
    public const int MaxRegistersPerRequestLimit = 125;
    public const int MaxBitsPerRequestLimit = 2000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    // --- TCP ---
    public string Host { get; init; } = "192.168.0.10";

    public int Port { get; init; } = 502;

    // --- RTU (serial) ---
    public string PortName { get; init; } = "COM1";

    public int BaudRate { get; init; } = 9600;

    public SerialParity Parity { get; init; } = SerialParity.None;

    public int DataBits { get; init; } = 8;

    public SerialStopBits StopBits { get; init; } = SerialStopBits.One;

    // --- Comuns ---

    /// <summary>Endereço do escravo (Unit ID / Slave ID).</summary>
    public int UnitId { get; init; } = 1;

    /// <summary>Ordem de bytes padrão das variáveis de 32/64 bits (cada variável pode sobrescrever com <c>@CDAB</c>).</summary>
    public ModbusByteOrder ByteOrder { get; init; } = ModbusByteOrder.ABCD;

    /// <summary>Máximo de registradores por requisição (o protocolo permite até 125).</summary>
    public int MaxRegistersPerRequest { get; init; } = MaxRegistersPerRequestLimit;

    /// <summary>
    /// Maior intervalo de registradores não cadastrados que ainda vale ler junto, numa única requisição.
    /// 0 = só agrupa endereços contíguos.
    /// </summary>
    public int MaxGap { get; init; } = 10;

    /// <summary>Registra cada quadro enviado/recebido (hexadecimal) no log em nível Debug.</summary>
    public bool LogTraffic { get; init; }

    public static ModbusDeviceSettings Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ModbusDeviceSettings();
        }

        return JsonSerializer.Deserialize<ModbusDeviceSettings>(json, Json) ?? new ModbusDeviceSettings();
    }

    public string Write() => JsonSerializer.Serialize(this, Json);

    /// <summary>Endereço legível do equipamento (ex.: <c>192.168.0.10:502 · escravo 1</c>).</summary>
    public string Describe(ProtocolType protocol) => protocol == ProtocolType.ModbusRtu
        ? $"{PortName} {BaudRate} {DataBits}{Parity.ToString()[0]}{(StopBits == SerialStopBits.One ? 1 : 2)} · escravo {UnitId}"
        : $"{Host}:{Port} · escravo {UnitId}";

    public IEnumerable<Error> Validate(ProtocolType protocol)
    {
        if (protocol == ProtocolType.ModbusTcp)
        {
            if (string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host.Any(char.IsWhiteSpace))
            {
                yield return Error.Validation("Modbus.Host", "Informe o IP ou nome do equipamento (sem espaços).");
            }

            if (Port is < 1 or > 65535)
            {
                yield return Error.Validation("Modbus.Port", "A porta TCP deve estar entre 1 e 65535.");
            }

            if (UnitId is < 0 or > 255)
            {
                yield return Error.Validation("Modbus.UnitId", "No Modbus TCP, o Unit ID deve estar entre 0 e 255.");
            }
        }

        if (protocol == ProtocolType.ModbusRtu)
        {
            if (string.IsNullOrWhiteSpace(PortName) || PortName.Length > 64)
            {
                yield return Error.Validation("Modbus.PortName", "Informe a porta serial (ex.: COM3).");
            }

            if (BaudRate is < 300 or > 921_600)
            {
                yield return Error.Validation("Modbus.BaudRate", "A velocidade deve estar entre 300 e 921600 bps.");
            }

            if (DataBits is not (7 or 8))
            {
                yield return Error.Validation("Modbus.DataBits", "Os bits de dados devem ser 7 ou 8 (o Modbus RTU usa 8).");
            }

            if (!Enum.IsDefined(Parity) || !Enum.IsDefined(StopBits))
            {
                yield return Error.Validation("Modbus.Parity", "Paridade ou bits de parada inválidos.");
            }

            if (UnitId is < 1 or > 247)
            {
                yield return Error.Validation("Modbus.UnitId", "No Modbus RTU, o endereço do escravo deve estar entre 1 e 247.");
            }
        }

        if (!Enum.IsDefined(ByteOrder))
        {
            yield return Error.Validation("Modbus.ByteOrder", "Ordem de bytes inválida.");
        }

        if (MaxRegistersPerRequest is < 1 or > MaxRegistersPerRequestLimit)
        {
            yield return Error.Validation("Modbus.MaxRegistersPerRequest", $"O máximo de registradores por leitura deve estar entre 1 e {MaxRegistersPerRequestLimit}.");
        }

        if (MaxGap is < 0 or > 100)
        {
            yield return Error.Validation("Modbus.MaxGap", "O intervalo máximo entre endereços agrupados deve estar entre 0 e 100.");
        }
    }
}

public static class ProtocolTypeModbusExtensions
{
    public static bool IsModbus(this ProtocolType protocol) => protocol is ProtocolType.ModbusTcp or ProtocolType.ModbusRtu;
}
