using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Acquisition;

public class DeviceSnapshotTests
{
    [Fact]
    public void From_InactiveDevice_IsNull()
    {
        var device = NewDevice();

        DeviceSnapshot.From(device).ShouldBeNull();
    }

    [Fact]
    public void From_ActiveDevice_CopiesAndComparesByValue()
    {
        var device = NewDevice();
        device.Activate();

        var first = DeviceSnapshot.From(device)!;
        var second = DeviceSnapshot.From(device)!;
        device.UpdateDetails(device.Name, device.Type, TimeSpan.FromSeconds(9), null);
        var changed = DeviceSnapshot.From(device)!;

        first.ShouldBe(second);
        first.ShouldNotBe(changed);
    }

    private static Device NewDevice()
    {
        var device = Device.Create("CLP", "PLC", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1)).Value;
        device.ConfigureConnection(ModbusTcpConnectionSettings.Create("10.0.0.1").Value);
        device.AddVariable(new VariableDefinition("t", null, DataType.Int16, ModbusAddress.Create(0).Value));
        return device;
    }
}
