using CodeControl.Core.Common;
using CodeControl.Core.Modbus;
using CodeControl.Core.Mqtt;

namespace CodeControl.Core.Devices;

/// <summary>
/// Regras que dependem só do próprio dispositivo. Regras que envolvem outros registros
/// (nome único no projeto) ficam na camada Application, que consulta o repositório.
/// </summary>
public static class DeviceValidator
{
    public static IEnumerable<Error> Validate(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (string.IsNullOrWhiteSpace(device.Name))
        {
            yield return Error.Validation(nameof(Device.Name), "Informe o nome do dispositivo.");
        }
        else if (device.Name.Trim().Length > Device.MaxNameLength)
        {
            yield return Error.Validation(nameof(Device.Name), $"O nome deve ter no máximo {Device.MaxNameLength} caracteres.");
        }

        foreach (var (field, value) in new[]
                 {
                     (nameof(Device.Manufacturer), device.Manufacturer),
                     (nameof(Device.Model), device.Model),
                     (nameof(Device.Location), device.Location),
                     (nameof(Device.Group), device.Group),
                 })
        {
            if (value is { Length: > Device.MaxTextLength })
            {
                yield return Error.Validation(field, $"O campo deve ter no máximo {Device.MaxTextLength} caracteres.");
            }
        }

        if (device.Description is { Length: > Device.MaxDescriptionLength })
        {
            yield return Error.Validation(nameof(Device.Description), $"A descrição deve ter no máximo {Device.MaxDescriptionLength} caracteres.");
        }

        if (!Enum.IsDefined(device.Protocol))
        {
            yield return Error.Validation(nameof(Device.Protocol), "Protocolo inválido.");
        }

        if (device.PollingIntervalMs is < Device.MinPollingIntervalMs or > Device.MaxPollingIntervalMs)
        {
            yield return Error.Validation(
                nameof(Device.PollingIntervalMs),
                $"O intervalo de aquisição deve estar entre {Device.MinPollingIntervalMs} ms e {Device.MaxPollingIntervalMs} ms.");
        }

        if (device.TimeoutMs is < 100 or > 120_000)
        {
            yield return Error.Validation(nameof(Device.TimeoutMs), "O timeout deve estar entre 100 ms e 120000 ms.");
        }

        if (device.RetryCount is < 0 or > 20)
        {
            yield return Error.Validation(nameof(Device.RetryCount), "O número de tentativas deve estar entre 0 e 20.");
        }

        if (device.ReconnectIntervalMs is < 500 or > 3_600_000)
        {
            yield return Error.Validation(nameof(Device.ReconnectIntervalMs), "O intervalo de reconexão deve estar entre 500 ms e 3600000 ms.");
        }

        if (device.Protocol.IsModbus())
        {
            ModbusDeviceSettings? settings = null;
            Error? parseError = null;
            try
            {
                settings = ModbusDeviceSettings.Read(device.ConnectionSettingsJson);
            }
            catch (System.Text.Json.JsonException)
            {
                parseError = Error.Validation(nameof(Device.ConnectionSettingsJson), "A configuração de comunicação Modbus está corrompida. Edite e salve o dispositivo novamente.");
            }

            if (parseError is not null)
            {
                yield return parseError;
            }
            else
            {
                foreach (var error in settings!.Validate(device.Protocol))
                {
                    yield return error;
                }
            }
        }

        if (device.Protocol == ProtocolType.EtherNetIp)
        {
            Rockwell.RockwellDeviceSettings? rockwell = null;
            try
            {
                rockwell = Rockwell.RockwellDeviceSettings.Read(device.ConnectionSettingsJson);
            }
            catch (System.Text.Json.JsonException)
            {
            }

            if (rockwell is null)
            {
                yield return Error.Validation(nameof(Device.ConnectionSettingsJson), "A configuração EtherNet/IP está corrompida. Edite e salve o dispositivo novamente.");
            }
            else
            {
                foreach (var error in rockwell.Validate())
                {
                    yield return error;
                }
            }
        }

        if (device.Protocol == ProtocolType.Mqtt)
        {
            MqttDeviceSettings? mqtt = null;
            Error? parseError = null;
            try
            {
                mqtt = MqttDeviceSettings.Read(device.ConnectionSettingsJson);
            }
            catch (System.Text.Json.JsonException)
            {
                parseError = Error.Validation(nameof(Device.ConnectionSettingsJson), "A configuração MQTT está corrompida. Edite e salve o dispositivo novamente.");
            }

            if (parseError is not null)
            {
                yield return parseError;
            }
            else
            {
                foreach (var error in mqtt!.Validate())
                {
                    yield return error;
                }
            }
        }
    }
}
