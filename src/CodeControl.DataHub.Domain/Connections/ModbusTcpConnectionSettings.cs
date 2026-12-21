using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Domain.Connections;

public sealed record ModbusTcpConnectionSettings : ConnectionSettings
{
    public const int DefaultPort = 502;
    public static readonly TimeSpan MinTimeout = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(60);

    private ModbusTcpConnectionSettings(
        string host, int port, byte unitId, TimeSpan timeout, ModbusFunction defaultFunction, int startAddress)
    {
        Host = host;
        Port = port;
        UnitId = unitId;
        Timeout = timeout;
        DefaultFunction = defaultFunction;
        StartAddress = startAddress;
    }

    public override ProtocolType Protocol => ProtocolType.ModbusTcp;

    public string Host { get; }

    public int Port { get; }

    public byte UnitId { get; }

    public TimeSpan Timeout { get; }

    /// <summary>Função de leitura usada pelas variáveis que não definem a sua.</summary>
    public ModbusFunction DefaultFunction { get; }

    /// <summary>Endereço inicial: os offsets das variáveis são somados a ele.</summary>
    public int StartAddress { get; }

    public static Result<ModbusTcpConnectionSettings> Create(
        string host,
        int port = DefaultPort,
        int unitId = 1,
        TimeSpan? timeout = null,
        ModbusFunction defaultFunction = ModbusFunction.HoldingRegisters,
        int startAddress = 0)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(1);
        var errors = new List<Error>();
        if (!HostName.IsValid(host))
        {
            errors.Add(Error.Validation("modbus.host", "Host inválido."));
        }

        if (port is < 1 or > 65535)
        {
            errors.Add(Error.Validation("modbus.port", "A porta deve estar entre 1 e 65535."));
        }

        if (unitId is < 0 or > 255)
        {
            errors.Add(Error.Validation("modbus.unitId", "O unit id deve estar entre 0 e 255."));
        }

        if (effectiveTimeout < MinTimeout || effectiveTimeout > MaxTimeout)
        {
            errors.Add(Error.Validation("modbus.timeout", $"O timeout deve estar entre {MinTimeout} e {MaxTimeout}."));
        }

        if (!Enum.IsDefined(defaultFunction))
        {
            errors.Add(Error.Validation("modbus.function", "Função Modbus inválida."));
        }

        if (startAddress is < 0 or > ushort.MaxValue)
        {
            errors.Add(Error.Validation("modbus.startAddress", $"O endereço inicial deve estar entre 0 e {ushort.MaxValue}."));
        }

        return errors.Count == 0
            ? new ModbusTcpConnectionSettings(host.Trim(), port, (byte)unitId, effectiveTimeout, defaultFunction, startAddress)
            : Result<ModbusTcpConnectionSettings>.Failure(errors);
    }
}
