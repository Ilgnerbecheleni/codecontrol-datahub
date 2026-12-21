using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Domain.Tests;

/// <summary>Atalhos para montar objetos válidos nos testes.</summary>
internal static class Builders
{
    public static Device ModbusDevice(string name = "CLP-01") =>
        Device.Create(name, "PLC", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1)).Value;

    public static Device MqttDevice(string name = "Sensor-01") =>
        Device.Create(name, "Sensor", ProtocolType.Mqtt, TimeSpan.FromSeconds(5)).Value;

    public static ModbusTcpConnectionSettings ModbusConnection(
        int startAddress = 0, ModbusFunction defaultFunction = ModbusFunction.HoldingRegisters) =>
        ModbusTcpConnectionSettings.Create("192.168.0.10", startAddress: startAddress, defaultFunction: defaultFunction).Value;

    public static VariableDefinition ModbusVar(
        string name = "Temperatura",
        DataType type = DataType.Float32,
        int offset = 0,
        ModbusFunction? function = ModbusFunction.HoldingRegisters,
        AccessMode access = AccessMode.Read,
        int? stringLength = null,
        Scaling? scaling = null) =>
        new(name, "°C", type, ModbusAddress.Create(offset, function, stringLength).Value, access, scaling);

    public static VariableDefinition MqttVar(string name = "Umidade", string topic = "planta/sensor1/umidade") =>
        new(name, "%", DataType.Float32, MqttTopicAddress.Create(topic).Value);
}
