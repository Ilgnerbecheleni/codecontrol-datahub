using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Devices;

/// <summary>Converte contratos ↔ domínio. Erros de formato viram <see cref="Result"/>, nunca exceções.</summary>
internal static class DeviceMapper
{
    public static Result<VariableDefinition> ToDefinition(VariableCommand command, ProtocolType protocol)
    {
        var errors = new List<Error>();
        var address = ToAddress(command, protocol, errors);
        var scaling = Scaling.Create(command.ScaleFactor, command.ScaleOffset);
        errors.AddRange(scaling.Errors);

        return errors.Count == 0
            ? new VariableDefinition(command.Name ?? string.Empty, command.Unit, command.DataType, address!, command.Access, scaling.Value)
            : Result<VariableDefinition>.Failure(errors);
    }

    public static Result<ConnectionSettings> ToSettings(ConnectionDto dto, ProtocolType protocol)
    {
        if (!ExactlyOneMatches(dto.Modbus, dto.Mqtt, protocol))
        {
            return Error.Validation("connection", $"Informe somente a configuração '{Key(protocol)}' para este device.");
        }

        if (dto.Modbus is { } m)
        {
            return ModbusTcpConnectionSettings
                .Create(m.Host, m.Port, m.UnitId, m.Timeout, m.DefaultFunction, m.StartAddress)
                .Map(s => (ConnectionSettings)s);
        }

        var q = dto.Mqtt!;
        CredentialRef? credentials = null;
        if (q.Credentials is { } c)
        {
            var credentialResult = CredentialRef.Create(c.Username, c.PasswordSecretName);
            if (credentialResult.IsFailure)
            {
                return Result<ConnectionSettings>.Failure(credentialResult.Errors);
            }

            credentials = credentialResult.Value;
        }

        return MqttConnectionSettings
            .Create(q.BrokerHost, q.Port, q.ClientId, q.BaseTopic, q.Qos, q.UseTls, credentials)
            .Map(s => (ConnectionSettings)s);
    }

    public static DeviceDto ToDto(Device device) => new(
        device.Id.Value,
        device.Name,
        device.Type,
        device.Protocol,
        device.ReadInterval,
        device.Status,
        new Dictionary<string, string>(device.Metadata, StringComparer.OrdinalIgnoreCase),
        device.Connection is null ? null : ToDto(device.Connection),
        [.. device.Variables.Select(ToDto)]);

    public static VariableDto ToDto(Variable v) => new(
        v.Id.Value,
        v.Name,
        v.Unit,
        v.DataType,
        v.Access,
        v.Address is ModbusAddress m ? new ModbusAddressDto(m.Offset, m.Function, m.StringLength, m.WordOrder) : null,
        v.Address is MqttTopicAddress t ? new MqttAddressDto(t.Topic, t.JsonPath) : null,
        v.Scaling.Factor,
        v.Scaling.Offset);

    private static ConnectionDto ToDto(ConnectionSettings settings) => settings switch
    {
        ModbusTcpConnectionSettings m => new ConnectionDto(Modbus: new ModbusConnectionDto(
            m.Host, m.Port, m.UnitId, m.Timeout, m.DefaultFunction, m.StartAddress)),
        MqttConnectionSettings q => new ConnectionDto(Mqtt: new MqttConnectionDto(
            q.BrokerHost,
            q.Port,
            q.ClientId,
            q.BaseTopic,
            q.Qos,
            q.UseTls,
            q.Credentials is null ? null : new CredentialDto(q.Credentials.Username, q.Credentials.PasswordSecretName))),
        _ => throw new NotSupportedException($"Conexão {settings.GetType().Name} sem mapeamento."),
    };

    private static VariableAddress? ToAddress(VariableCommand command, ProtocolType protocol, List<Error> errors)
    {
        if (!ExactlyOneMatches(command.Modbus, command.Mqtt, protocol))
        {
            errors.Add(Error.Validation("variable.address", $"Informe somente o endereço '{Key(protocol)}' para este device."));
            return null;
        }

        Result<VariableAddress> result = command.Modbus is { } m
            ? ModbusAddress.Create(m.Offset, m.Function, m.StringLength, m.WordOrder).Map(a => (VariableAddress)a)
            : MqttTopicAddress.Create(command.Mqtt!.Topic, command.Mqtt.JsonPath).Map(a => (VariableAddress)a);

        errors.AddRange(result.Errors);
        return result.IsSuccess ? result.Value : null;
    }

    private static bool ExactlyOneMatches(object? modbus, object? mqtt, ProtocolType protocol) => protocol switch
    {
        ProtocolType.ModbusTcp => modbus is not null && mqtt is null,
        ProtocolType.Mqtt => mqtt is not null && modbus is null,
        _ => false,
    };

    private static string Key(ProtocolType protocol) => protocol == ProtocolType.ModbusTcp ? "modbus" : "mqtt";
}
