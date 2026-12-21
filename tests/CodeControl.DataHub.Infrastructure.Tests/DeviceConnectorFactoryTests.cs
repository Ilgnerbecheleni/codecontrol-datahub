using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Infrastructure.Connectors;
using CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeControl.DataHub.Infrastructure.Tests;

public class DeviceConnectorFactoryTests
{
    private readonly DeviceConnectorFactory _sut = new([new ModbusTcpConnectorProvider(NullLoggerFactory.Instance)]);

    [Fact]
    public void Modbus_CreatesModbusConnector()
    {
        var device = new DeviceSnapshot(DeviceId.New(), "d", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1),
            ModbusTcpConnectionSettings.Create("127.0.0.1").Value, []);

        _sut.Create(device).ShouldBeOfType<ModbusTcpConnector>();
    }

    [Fact]
    public void Mqtt_IsNotSupportedYet()
    {
        var device = new DeviceSnapshot(DeviceId.New(), "d", ProtocolType.Mqtt, TimeSpan.FromSeconds(1),
            MqttConnectionSettings.Create("broker").Value, []);

        _sut.Supports(ProtocolType.Mqtt).ShouldBeFalse();
        Should.Throw<NotSupportedException>(() => _sut.Create(device));
    }
}
