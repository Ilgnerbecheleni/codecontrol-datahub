using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using Shouldly;
using static CodeControl.DataHub.Domain.Tests.Builders;

namespace CodeControl.DataHub.Domain.Tests;

public class DeviceTests
{
    [Fact]
    public void Create_ValidData_StartsInactiveWithoutConnection()
    {
        var result = Device.Create("  CLP-01 ", "PLC", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1),
            new Dictionary<string, string> { ["linha"] = "3" });

        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("CLP-01");
        result.Value.Status.ShouldBe(DeviceStatus.Inactive);
        result.Value.Connection.ShouldBeNull();
        result.Value.Metadata["LINHA"].ShouldBe("3");
    }

    [Fact]
    public void Create_InvalidData_ReportsAllErrorsAtOnce()
    {
        var result = Device.Create("", " ", ProtocolType.ModbusTcp, TimeSpan.FromMilliseconds(10));

        result.IsFailure.ShouldBeTrue();
        result.Errors.Select(e => e.Code).ShouldBe(["device.name", "device.type", "device.readInterval"], ignoreOrder: true);
    }

    [Fact]
    public void Activate_WithoutConnectionAndVariables_Fails()
    {
        var device = ModbusDevice();

        var result = device.Activate();

        result.Errors.Select(e => e.Code).ShouldBe(["device.connection", "device.variables"], ignoreOrder: true);
        device.Status.ShouldBe(DeviceStatus.Inactive);
    }

    [Fact]
    public void Activate_WithConnectionAndVariable_BecomesActive()
    {
        var device = ModbusDevice();
        device.AddVariable(ModbusVar()).IsSuccess.ShouldBeTrue();
        device.ConfigureConnection(ModbusConnection()).IsSuccess.ShouldBeTrue();

        device.Activate().IsSuccess.ShouldBeTrue();

        device.Status.ShouldBe(DeviceStatus.Active);
    }

    [Fact]
    public void ConfigureConnection_OtherProtocol_Fails()
    {
        var device = MqttDevice();

        var result = device.ConfigureConnection(ModbusConnection());

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("connection.protocol");
        device.Connection.ShouldBeNull();
    }

    [Fact]
    public void ConfigureConnection_StartAddressOverflowsExistingVariable_FailsAndKeepsPrevious()
    {
        var device = ModbusDevice();
        device.AddVariable(ModbusVar(offset: 65_000)).IsSuccess.ShouldBeTrue();

        var result = device.ConfigureConnection(ModbusConnection(startAddress: 1_000));

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("modbus.offset");
        device.Connection.ShouldBeNull();
    }

    [Fact]
    public void ConfigureConnection_DefaultBitFunctionWithFloatVariable_Fails()
    {
        var device = ModbusDevice();
        device.AddVariable(ModbusVar(function: null)).IsSuccess.ShouldBeTrue();

        var result = device.ConfigureConnection(ModbusConnection(defaultFunction: Variables.ModbusFunction.Coils));

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("modbus.function");
    }

    [Fact]
    public void AddVariable_DuplicateNameIgnoringCase_IsConflict()
    {
        var device = ModbusDevice();
        device.AddVariable(ModbusVar("Pressao")).IsSuccess.ShouldBeTrue();

        var result = device.AddVariable(ModbusVar("PRESSAO", offset: 10));

        var error = result.Errors.ShouldHaveSingleItem();
        error.Kind.ShouldBe(ErrorKind.Conflict);
        device.Variables.Count.ShouldBe(1);
    }

    [Fact]
    public void AddVariable_AddressOfOtherProtocol_Fails()
    {
        var device = ModbusDevice();

        var result = device.AddVariable(MqttVar());

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("variable.address");
    }

    [Fact]
    public void UpdateVariable_KeepsSameNameForItself()
    {
        var device = ModbusDevice();
        var variable = device.AddVariable(ModbusVar("Vazao")).Value;

        var result = device.UpdateVariable(variable.Id, ModbusVar("Vazao", offset: 20));

        result.IsSuccess.ShouldBeTrue();
        ((Variables.ModbusAddress)variable.Address).Offset.ShouldBe(20);
    }

    [Fact]
    public void UpdateVariable_Unknown_IsNotFound()
    {
        var result = ModbusDevice().UpdateVariable(Variables.VariableId.New(), ModbusVar());

        result.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.NotFound);
    }

    [Fact]
    public void RemoveVariable_LastOfActiveDevice_IsConflict()
    {
        var device = ModbusDevice();
        var variable = device.AddVariable(ModbusVar()).Value;
        device.ConfigureConnection(ModbusConnection());
        device.Activate();

        var result = device.RemoveVariable(variable.Id);

        result.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.Conflict);
        device.Variables.ShouldHaveSingleItem();
    }
}
