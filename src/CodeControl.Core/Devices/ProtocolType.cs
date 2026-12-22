namespace CodeControl.Core.Devices;

/// <summary>Protocolos conhecidos. Só os que têm driver registrado no Runtime podem adquirir dados.</summary>
public enum ProtocolType
{
    Simulator,
    ModbusTcp,
    ModbusRtu,
    Mqtt,

    /// <summary>Variáveis calculadas por expressão a partir de outras variáveis (seção 27).</summary>
    Calculated,
}

public static class ProtocolTypeExtensions
{
    public static string DisplayName(this ProtocolType protocol) => protocol switch
    {
        ProtocolType.Simulator => "Simulador interno",
        ProtocolType.ModbusTcp => "Modbus TCP",
        ProtocolType.ModbusRtu => "Modbus RTU",
        ProtocolType.Mqtt => "MQTT",
        ProtocolType.Calculated => "Variáveis calculadas",
        _ => protocol.ToString(),
    };
}
