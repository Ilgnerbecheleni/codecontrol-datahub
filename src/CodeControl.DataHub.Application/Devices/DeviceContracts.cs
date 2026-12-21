using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Devices;

// Contratos de entrada e saída da camada Application. São tipos simples (primitivos e enums)
// para que a API possa serializá-los sem conhecer os objetos de valor do domínio.

public sealed record CreateDeviceCommand(
    string Name,
    string Type,
    ProtocolType Protocol,
    TimeSpan ReadInterval,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record UpdateDeviceCommand(
    string Name,
    string Type,
    TimeSpan ReadInterval,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Exatamente um entre <see cref="Modbus"/> e <see cref="Mqtt"/>, conforme o protocolo do device.</summary>
public sealed record VariableCommand(
    string Name,
    string? Unit,
    DataType DataType,
    AccessMode Access = AccessMode.Read,
    ModbusAddressDto? Modbus = null,
    MqttAddressDto? Mqtt = null,
    double ScaleFactor = 1,
    double ScaleOffset = 0);

public sealed record ModbusAddressDto(
    int Offset,
    ModbusFunction? Function = null,
    int? StringLength = null,
    WordOrder WordOrder = WordOrder.HighWordFirst);

public sealed record MqttAddressDto(string Topic, string? JsonPath = null);

/// <summary>Exatamente um entre <see cref="Modbus"/> e <see cref="Mqtt"/>, conforme o protocolo do device.</summary>
public sealed record ConnectionDto(ModbusConnectionDto? Modbus = null, MqttConnectionDto? Mqtt = null);

public sealed record ModbusConnectionDto(
    string Host,
    int Port = ModbusTcpConnectionSettings.DefaultPort,
    int UnitId = 1,
    TimeSpan? Timeout = null,
    ModbusFunction DefaultFunction = ModbusFunction.HoldingRegisters,
    int StartAddress = 0);

public sealed record MqttConnectionDto(
    string BrokerHost,
    int Port = MqttConnectionSettings.DefaultPort,
    string? ClientId = null,
    string? BaseTopic = null,
    MqttQos Qos = MqttQos.AtLeastOnce,
    bool UseTls = false,
    CredentialDto? Credentials = null);

/// <summary>Só o nome do segredo trafega: a senha em si fica em variável de ambiente.</summary>
public sealed record CredentialDto(string Username, string PasswordSecretName);

public sealed record VariableDto(
    Guid Id,
    string Name,
    string? Unit,
    DataType DataType,
    AccessMode Access,
    ModbusAddressDto? Modbus,
    MqttAddressDto? Mqtt,
    double ScaleFactor,
    double ScaleOffset);

public sealed record DeviceDto(
    Guid Id,
    string Name,
    string Type,
    ProtocolType Protocol,
    TimeSpan ReadInterval,
    DeviceStatus Status,
    IReadOnlyDictionary<string, string> Metadata,
    ConnectionDto? Connection,
    IReadOnlyList<VariableDto> Variables);
