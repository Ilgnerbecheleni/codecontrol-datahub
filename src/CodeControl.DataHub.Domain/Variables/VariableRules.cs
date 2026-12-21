using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Domain.Variables;

/// <summary>
/// Regras de consistência de uma variável: nome, escala × tipo e endereço × protocolo.
/// Regras que dependem da conexão (função padrão, endereço inicial) só são checadas quando há conexão.
/// </summary>
internal static class VariableRules
{
    public const int MaxNameLength = 100;
    public const int MaxUnitLength = 20;

    public static IEnumerable<Error> Validate(
        VariableDefinition definition, ProtocolType deviceProtocol, ConnectionSettings? connection)
    {
        var name = definition.Name;
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameLength)
        {
            yield return Error.Validation("variable.name", $"O nome da variável é obrigatório e deve ter até {MaxNameLength} caracteres.");
        }

        if (definition.Unit is { Length: > MaxUnitLength })
        {
            yield return Error.Validation("variable.unit", $"A unidade deve ter até {MaxUnitLength} caracteres.");
        }

        if (!Enum.IsDefined(definition.DataType))
        {
            yield return Error.Validation("variable.dataType", "Tipo de dado inválido.");
            yield break;
        }

        if (!Enum.IsDefined(definition.Access))
        {
            yield return Error.Validation("variable.access", "Modo de acesso inválido.");
        }

        var scaling = definition.Scaling ?? Scaling.Identity;
        if (!definition.DataType.IsNumeric() && !scaling.IsIdentity)
        {
            yield return Error.Validation(
                "variable.scaling",
                $"Escala e offset só se aplicam a tipos numéricos. Para {definition.DataType}, use fator 1 e offset 0.");
        }

        if (definition.Address.Protocol != deviceProtocol)
        {
            yield return Error.Validation(
                "variable.address",
                $"O endereço é de {definition.Address.Protocol}, mas o device usa {deviceProtocol}.");
            yield break;
        }

        if (definition.Address is ModbusAddress modbus)
        {
            foreach (var error in ValidateModbus(definition, modbus, connection as ModbusTcpConnectionSettings))
            {
                yield return error;
            }
        }
    }

    private static IEnumerable<Error> ValidateModbus(
        VariableDefinition definition, ModbusAddress address, ModbusTcpConnectionSettings? connection)
    {
        var type = definition.DataType;
        if (type == DataType.String && address.StringLength is null)
        {
            yield return Error.Validation("modbus.stringLength", "Variáveis String precisam de tamanho (stringLength).");
        }
        else if (type != DataType.String && address.StringLength is not null)
        {
            yield return Error.Validation("modbus.stringLength", "stringLength só vale para variáveis String.");
        }

        var function = address.Function ?? connection?.DefaultFunction;
        if (function is { } f)
        {
            if (f.IsBitFunction() && type != DataType.Bool)
            {
                yield return Error.Validation("modbus.function", $"{f} só lê bits: o tipo de dado precisa ser Bool.");
            }

            if (definition.Access.CanWrite() && !f.IsWritable())
            {
                yield return Error.Validation("modbus.function", $"{f} é somente leitura: use Coils ou HoldingRegisters para escrita.");
            }
        }

        var start = connection?.StartAddress ?? 0;
        var count = function is { } fn && fn.IsBitFunction() ? 1 : type.RegisterCount(address.StringLength);
        var last = start + address.Offset + count - 1;
        if (last > ushort.MaxValue)
        {
            yield return Error.Validation(
                "modbus.offset",
                $"O endereço final ({last}) passa de {ushort.MaxValue} (início {start} + offset {address.Offset} + {count} registrador(es)).");
        }
    }
}
