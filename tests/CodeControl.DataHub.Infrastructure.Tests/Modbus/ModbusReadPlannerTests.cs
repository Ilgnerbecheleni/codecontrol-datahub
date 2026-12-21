using CodeControl.DataHub.Domain.Variables;
using CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;
using Shouldly;

namespace CodeControl.DataHub.Infrastructure.Tests.Modbus;

public class ModbusReadPlannerTests
{
    [Fact]
    public void NearbyRegisters_AreMergedIntoOneBlock()
    {
        var blocks = ModbusReadPlanner.Plan([Item(0, 1), Item(1, 2), Item(10, 2)]);

        var block = blocks.ShouldHaveSingleItem();
        (block.Start, block.Count).ShouldBe((0, 12));
        block.Items.Count.ShouldBe(3);
    }

    [Fact]
    public void FarRegisters_AndDifferentFunctions_AreSplit()
    {
        var blocks = ModbusReadPlanner.Plan([
            Item(0, 1),
            Item(500, 1),
            Item(0, 1, ModbusFunction.Coils),
        ]);

        blocks.Count.ShouldBe(3);
    }

    [Fact]
    public void Block_NeverExceedsProtocolLimit()
    {
        var items = Enumerable.Range(0, 100).Select(i => Item(i * 2, 2)).ToList(); // 200 registradores contíguos

        var blocks = ModbusReadPlanner.Plan(items);

        blocks.ShouldAllBe(b => b.Count <= ModbusReadPlanner.MaxRegistersPerRead);
        blocks.Sum(b => b.Items.Count).ShouldBe(100);
    }

    [Fact]
    public void OverlappingItems_ShareTheBlock()
    {
        var block = ModbusReadPlanner.Plan([Item(0, 2), Item(1, 1)]).ShouldHaveSingleItem();

        block.Count.ShouldBe(2);
    }

    private static ModbusReadItem Item(int address, int count, ModbusFunction function = ModbusFunction.HoldingRegisters) =>
        new(ModbusValueCodecTests.Var(DataType.UInt16, offset: address), function, address, count);
}
