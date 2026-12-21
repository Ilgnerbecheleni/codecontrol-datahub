using CodeControl.DataHub.Domain.Variables;
using Shouldly;
using static CodeControl.DataHub.Domain.Tests.Builders;

namespace CodeControl.DataHub.Domain.Tests;

public class VariableRulesTests
{
    [Theory]
    [InlineData(ModbusFunction.Coils)]
    [InlineData(ModbusFunction.DiscreteInputs)]
    public void BitFunction_RequiresBool(ModbusFunction function)
    {
        var device = ModbusDevice();

        device.AddVariable(ModbusVar(type: DataType.Int16, function: function)).IsFailure.ShouldBeTrue();
        device.AddVariable(ModbusVar(type: DataType.Bool, function: function)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(ModbusFunction.InputRegisters, false)]
    [InlineData(ModbusFunction.HoldingRegisters, true)]
    public void Write_OnlyOnWritableFunctions(ModbusFunction function, bool expected)
    {
        var result = ModbusDevice().AddVariable(ModbusVar(type: DataType.UInt16, function: function, access: AccessMode.ReadWrite));

        result.IsSuccess.ShouldBe(expected);
    }

    [Fact]
    public void String_RequiresLength_AndOthersRejectIt()
    {
        var device = ModbusDevice();

        device.AddVariable(ModbusVar("s1", DataType.String)).Errors.ShouldHaveSingleItem().Code.ShouldBe("modbus.stringLength");
        device.AddVariable(ModbusVar("i1", DataType.Int16, stringLength: 4)).Errors.ShouldHaveSingleItem().Code.ShouldBe("modbus.stringLength");
        device.AddVariable(ModbusVar("s2", DataType.String, stringLength: 10)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(DataType.UInt16, 65_535, true)]
    [InlineData(DataType.Float32, 65_535, false)] // 2 registradores: 65535..65536
    [InlineData(DataType.Float32, 65_534, true)]
    public void Offset_MustFitInAddressSpace(DataType type, int offset, bool expected)
    {
        ModbusDevice().AddVariable(ModbusVar(type: type, offset: offset)).IsSuccess.ShouldBe(expected);
    }

    [Theory]
    [InlineData(DataType.Bool)]
    [InlineData(DataType.String)]
    public void Scaling_NotAllowedForNonNumeric(DataType type)
    {
        var scaling = Scaling.Create(0.1, 0).Value;
        var function = type == DataType.Bool ? ModbusFunction.Coils : ModbusFunction.HoldingRegisters;
        int? length = type == DataType.String ? 8 : null;

        var result = ModbusDevice().AddVariable(ModbusVar(type: type, function: function, stringLength: length, scaling: scaling));

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("variable.scaling");
    }

    [Fact]
    public void Scaling_AllowedForNumeric()
    {
        var scaling = Scaling.Create(0.1, -40).Value;

        var variable = ModbusDevice().AddVariable(ModbusVar(type: DataType.Int16, scaling: scaling)).Value;

        variable.Scaling.Apply(500).ShouldBe(10, tolerance: 1e-9);
    }

    [Fact]
    public void MqttVariable_OnMqttDevice_IsValid()
    {
        MqttDevice().AddVariable(MqttVar()).IsSuccess.ShouldBeTrue();
    }
}
