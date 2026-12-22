using CodeControl.Core.Common;
using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Simulation;
using CodeControl.Core.Storage;

namespace CodeControl.Core.Variables;

/// <summary>Validação de uma variável isolada. Nome único por dispositivo é checado na Application.</summary>
public static class VariableValidator
{
    public static IEnumerable<Error> Validate(Variable variable, ProtocolType protocol)
    {
        ArgumentNullException.ThrowIfNull(variable);

        if (variable.DeviceId == Guid.Empty)
        {
            yield return Error.Validation(nameof(Variable.DeviceId), "Selecione o dispositivo da variável.");
        }

        if (string.IsNullOrWhiteSpace(variable.Name))
        {
            yield return Error.Validation(nameof(Variable.Name), "Informe o nome da variável.");
        }
        else if (variable.Name.Trim().Length > Variable.MaxNameLength)
        {
            yield return Error.Validation(nameof(Variable.Name), $"O nome deve ter no máximo {Variable.MaxNameLength} caracteres.");
        }

        if (!Enum.IsDefined(variable.DataType))
        {
            yield return Error.Validation(nameof(Variable.DataType), "Tipo de dado inválido.");
            yield break;
        }

        if (variable.Address is { Length: > Variable.MaxAddressLength })
        {
            yield return Error.Validation(nameof(Variable.Address), $"O endereço deve ter no máximo {Variable.MaxAddressLength} caracteres.");
        }

        if (protocol != ProtocolType.Simulator && string.IsNullOrWhiteSpace(variable.Address))
        {
            yield return Error.Validation(nameof(Variable.Address), "Informe o endereço ou tópico da variável.");
        }

        if (variable.Unit is { Length: > Variable.MaxUnitLength })
        {
            yield return Error.Validation(nameof(Variable.Unit), $"A unidade deve ter no máximo {Variable.MaxUnitLength} caracteres.");
        }

        if (variable.Decimals is < 0 or > 10)
        {
            yield return Error.Validation(nameof(Variable.Decimals), "As casas decimais devem estar entre 0 e 10.");
        }

        if (variable.MinValue is { } min && variable.MaxValue is { } max && min > max)
        {
            yield return Error.Validation(nameof(Variable.MinValue), "O valor mínimo não pode ser maior que o máximo.");
        }

        foreach (var (field, value) in new[]
                 {
                     (nameof(Variable.AcquisitionIntervalMs), variable.AcquisitionIntervalMs),
                     (nameof(Variable.StorageIntervalMs), variable.StorageIntervalMs),
                     (nameof(Variable.StaleTimeoutMs), variable.StaleTimeoutMs),
                 })
        {
            if (value is < Device.MinPollingIntervalMs or > Device.MaxPollingIntervalMs)
            {
                yield return Error.Validation(field, $"O intervalo deve estar entre {Device.MinPollingIntervalMs} ms e {Device.MaxPollingIntervalMs} ms.");
            }
        }

        if (variable.Deadband < 0 || !double.IsFinite(variable.Deadband))
        {
            yield return Error.Validation(nameof(Variable.Deadband), "O deadband deve ser um número maior ou igual a zero.");
        }

        foreach (var error in ValidateStorage(variable))
        {
            yield return error;
        }

        if (variable.ScalingMode != ScalingMode.None && !variable.DataType.IsNumeric())
        {
            yield return Error.Validation(nameof(Variable.ScalingMode), "Conversão de engenharia só se aplica a tipos numéricos.");
        }

        if (variable.ScalingMode == ScalingMode.FactorOffset)
        {
            if (!double.IsFinite(variable.Factor) || variable.Factor == 0)
            {
                yield return Error.Validation(nameof(Variable.Factor), "O fator multiplicador deve ser um número diferente de zero.");
            }

            if (!double.IsFinite(variable.Offset))
            {
                yield return Error.Validation(nameof(Variable.Offset), "O offset deve ser um número válido.");
            }
        }

        if (variable.ScalingMode == ScalingMode.Linear)
        {
            if (variable.RawMin == variable.RawMax)
            {
                yield return Error.Validation(nameof(Variable.RawMax), "Na escala linear, o bruto mínimo deve ser diferente do bruto máximo.");
            }

            if (variable.EngineeringMin == variable.EngineeringMax)
            {
                yield return Error.Validation(nameof(Variable.EngineeringMax), "Na escala linear, a engenharia mínima deve ser diferente da máxima.");
            }
        }

        if (protocol.IsModbus())
        {
            if (!ModbusAddress.TryParse(variable.Address, out var address, out var addressError))
            {
                yield return Error.Validation(nameof(Variable.Address), addressError);
            }
            else
            {
                foreach (var error in address.ValidateFor(variable.DataType))
                {
                    yield return error;
                }

                if (variable.AllowWrite && !address.IsWritableArea)
                {
                    yield return Error.Validation(nameof(Variable.AllowWrite), "Entradas discretas e registradores de entrada são somente leitura no Modbus.");
                }
            }
        }

        if (protocol == ProtocolType.EtherNetIp)
        {
            if (!Rockwell.RockwellTagAddress.TryParse(variable.Address, out var tag, out var tagError))
            {
                yield return Error.Validation(nameof(Variable.Address), tagError);
            }
            else
            {
                foreach (var error in tag.ValidateFor(variable.DataType))
                {
                    yield return error;
                }

                if (variable.AllowWrite && tag.Bit is not null)
                {
                    yield return Error.Validation(nameof(Variable.AllowWrite), "Escrita em bit de inteiro não é suportada: exigiria ler, alterar e regravar o inteiro sem garantia de atomicidade. Use uma tag BOOL.");
                }
            }
        }

        if (protocol == ProtocolType.Mqtt)
        {
            MqttVariableSettings? mqtt = null;
            Error? parseError = null;
            try
            {
                mqtt = MqttVariableSettings.Read(variable.ProtocolSettingsJson);
            }
            catch (System.Text.Json.JsonException)
            {
                parseError = Error.Validation(nameof(Variable.ProtocolSettingsJson), "A configuração MQTT da variável está corrompida. Edite e salve novamente.");
            }

            if (parseError is not null)
            {
                yield return parseError;
            }
            else
            {
                foreach (var error in mqtt!.Validate(variable))
                {
                    yield return error;
                }
            }
        }

        if (protocol == ProtocolType.Calculated)
        {
            foreach (var error in ValidateCalculated(variable))
            {
                yield return error;
            }
        }

        if (protocol == ProtocolType.Simulator)
        {
            foreach (var error in SimulatorSignalSettings.Validate(variable.Simulation))
            {
                yield return error;
            }
        }
    }

    private static IEnumerable<Error> ValidateCalculated(Variable variable)
    {
        if (variable.DataType is DataType.String or DataType.DateTime)
        {
            yield return Error.Validation(nameof(Variable.DataType), "Variável calculada deve ser numérica ou booleana.");
        }

        if (variable.AllowWrite)
        {
            yield return Error.Validation(nameof(Variable.AllowWrite), "Variável calculada é somente leitura.");
        }

        if (!string.IsNullOrWhiteSpace(variable.Address) && !Calculations.CalculatedExpression.TryParse(variable.Address, out _, out var error))
        {
            yield return Error.Validation(nameof(Variable.Address), "Expressão: " + error);
        }
    }

    private static IEnumerable<Error> ValidateStorage(Variable variable)
    {
        if (!variable.StoreHistory)
        {
            yield break;
        }

        VariableStorageSettings settings;
        try
        {
            settings = VariableStorageSettings.Read(variable.StorageSettingsJson);
        }
        catch (System.Text.Json.JsonException)
        {
            settings = null!;
        }

        if (settings is null)
        {
            yield return Error.Validation(nameof(Variable.StorageSettingsJson), "A configuração de armazenamento está corrompida. Edite e salve novamente.");
            yield break;
        }

        foreach (var error in settings.Validate(variable.StorageIntervalMs, variable.Deadband, variable.Id))
        {
            yield return error;
        }

        if (StorageTargetSet.Parse(variable.StorageTargets).IsEmpty)
        {
            yield return Error.Validation(nameof(Variable.StorageTargets), "Escolha pelo menos um destino (banco interno ou externo) ou desligue o histórico.");
        }

        if (settings.Policy is (StoragePolicy.Deadband or StoragePolicy.Percent or StoragePolicy.Event) && !variable.DataType.IsNumeric() && variable.DataType != DataType.Boolean)
        {
            yield return Error.Validation("Policy", "Políticas por deadband, percentual ou condição só se aplicam a variáveis numéricas.");
        }
    }
}
