using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;
using Shouldly;

namespace CodeControl.DataHub.Infrastructure.Tests.Modbus;

public class ModbusValueCodecTests
{
    [Fact]
    public void Decode_Int16AndUInt16_AreBigEndian()
    {
        byte[] data = [0xFF, 0x38]; // -200 em int16, 65336 em uint16

        ModbusValueCodec.DecodeRegisters(data, DataType.Int16, WordOrder.HighWordFirst, null).Number.ShouldBe(-200);
        ModbusValueCodec.DecodeRegisters(data, DataType.UInt16, WordOrder.HighWordFirst, null).Number.ShouldBe(65336);
    }

    [Theory]
    [InlineData(WordOrder.HighWordFirst, new byte[] { 0x00, 0x01, 0x86, 0xA0 })]
    [InlineData(WordOrder.LowWordFirst, new byte[] { 0x86, 0xA0, 0x00, 0x01 })]
    public void Decode_Int32_RespectsWordOrder(WordOrder order, byte[] data) =>
        ModbusValueCodec.DecodeRegisters(data, DataType.Int32, order, null).Number.ShouldBe(100_000);

    [Fact]
    public void Decode_Float32()
    {
        byte[] data = [0x41, 0xC8, 0x00, 0x00]; // 25.0f

        ModbusValueCodec.DecodeRegisters(data, DataType.Float32, WordOrder.HighWordFirst, null).Number.ShouldBe(25.0);
    }

    [Fact]
    public void Decode_String_TrimsPadding()
    {
        byte[] data = [(byte)'A', (byte)'B', (byte)'C', 0x00];

        ModbusValueCodec.DecodeRegisters(data, DataType.String, WordOrder.HighWordFirst, 4).Text.ShouldBe("ABC");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(9, true)]
    public void DecodeBit_LsbFirst(int index, bool expected) =>
        ModbusValueCodec.DecodeBit([0b0000_0101, 0b0000_0010], index).ShouldBe(expected);

    [Fact]
    public void Encode_AppliesReverseScalingAndRounds()
    {
        var variable = Var(DataType.Int16, Scaling.Create(0.1, 0).Value);

        var bytes = ModbusValueCodec.EncodeRegisters(ReadingValue.FromNumber(-20.04), variable).Value;

        bytes.ShouldBe(new byte[] { 0xFF, 0x38 }); // -200
    }

    [Fact]
    public void Encode_OutOfRange_Fails()
    {
        var result = ModbusValueCodec.EncodeRegisters(ReadingValue.FromNumber(70_000), Var(DataType.UInt16));

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("write.value");
    }

    [Fact]
    public void Encode_WrongKind_Fails() =>
        ModbusValueCodec.EncodeRegisters(ReadingValue.FromText("x"), Var(DataType.Float32)).IsFailure.ShouldBeTrue();

    [Theory]
    [InlineData(WordOrder.HighWordFirst)]
    [InlineData(WordOrder.LowWordFirst)]
    public void Encode_ThenDecode_RoundTrips(WordOrder order)
    {
        var variable = Var(DataType.Float32, wordOrder: order);

        var bytes = ModbusValueCodec.EncodeRegisters(ReadingValue.FromNumber(-12.5), variable).Value;

        ModbusValueCodec.DecodeRegisters(bytes, DataType.Float32, order, null).Number.ShouldBe(-12.5);
    }

    internal static VariableSnapshot Var(
        DataType type, Scaling? scaling = null, WordOrder wordOrder = WordOrder.HighWordFirst, int offset = 0,
        ModbusFunction function = ModbusFunction.HoldingRegisters, int? stringLength = null) =>
        new(VariableId.New(), $"{type}-{offset}", type,
            ModbusAddress.Create(offset, function, stringLength, wordOrder).Value, AccessMode.ReadWrite, scaling ?? Scaling.Identity);
}
