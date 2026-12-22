using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Protocols.Modbus;
using CodeControl.Runtime.Engine;

namespace CodeControl.UnitTests;

public class ModbusAddressTests
{
    // Formulário simplificado: tipo de registrador na lista + só o número (ex.: tensão do PAC4200 = 03 Holding, 7, Float32).
    [Theory]
    [InlineData(ModbusArea.HoldingRegister, "7", "HR:7")]
    [InlineData(ModbusArea.InputRegister, " 12 ", "IR:12")]
    [InlineData(ModbusArea.Coil, "5", "CO:5")]
    [InlineData(ModbusArea.DiscreteInput, "2", "DI:2")]
    [InlineData(ModbusArea.HoldingRegister, "40101", "HR:40101")]
    [InlineData(ModbusArea.HoldingRegister, "7@CDAB", "HR:7@CDAB")]
    [InlineData(ModbusArea.HoldingRegister, "IR:3", "IR:3")]
    [InlineData(null, "40101", "40101")]
    public void Compose_PrefixesTheChosenArea(ModbusArea? area, string text, string expected)
    {
        ModbusAddress.Compose(area, text).ShouldBe(expected);
    }

    [Fact]
    public void Compose_PlainNumberIsADirectOffset_NotModicon()
    {
        ModbusAddress.TryParse(ModbusAddress.Compose(ModbusArea.HoldingRegister, "7"), out var address, out _).ShouldBeTrue();
        address.ShouldBe(new ModbusAddress(ModbusArea.HoldingRegister, 7));
        address.ModiconNumber().ShouldBe("400008");
    }

    [Theory]
    [InlineData("HR:7", ModbusArea.HoldingRegister, "7")]
    [InlineData("ir:12.3", ModbusArea.InputRegister, "12.3")]
    [InlineData("CO:5", ModbusArea.Coil, "5")]
    [InlineData("HR:100#10@CDAB", ModbusArea.HoldingRegister, "100#10@CDAB")]
    [InlineData("40101", null, "40101")]
    [InlineData("300001", null, "300001")]
    public void Split_RoundTripsSavedAddresses(string saved, ModbusArea? area, string text)
    {
        var (splitArea, splitText) = ModbusAddress.Split(saved);
        splitArea.ShouldBe(area);
        splitText.ShouldBe(text);
        ModbusAddress.Compose(splitArea, splitText).ShouldBe(saved.ToUpperInvariant().StartsWith("IR", StringComparison.Ordinal) ? "IR:12.3" : saved);
    }

    [Theory]
    [InlineData("HR:100", ModbusArea.HoldingRegister, 100)]
    [InlineData("hr 7", ModbusArea.HoldingRegister, 7)]
    [InlineData("IR:0", ModbusArea.InputRegister, 0)]
    [InlineData("CO:12", ModbusArea.Coil, 12)]
    [InlineData("DI:3", ModbusArea.DiscreteInput, 3)]
    [InlineData("40001", ModbusArea.HoldingRegister, 0)]
    [InlineData("40101", ModbusArea.HoldingRegister, 100)]
    [InlineData("300001", ModbusArea.InputRegister, 0)]
    [InlineData("465536", ModbusArea.HoldingRegister, 65535)]
    [InlineData("00013", ModbusArea.Coil, 12)]
    [InlineData("10004", ModbusArea.DiscreteInput, 3)]
    public void Parses_PrefixAndModiconFormats(string text, ModbusArea area, int offset)
    {
        ModbusAddress.TryParse(text, out var address, out var error).ShouldBeTrue(error);
        address.Area.ShouldBe(area);
        address.Offset.ShouldBe((ushort)offset);
    }

    [Fact]
    public void Parses_BitLengthAndByteOrderSuffixes()
    {
        ModbusAddress.TryParse("HR:10.3", out var bit, out _).ShouldBeTrue();
        bit.Bit.ShouldBe(3);
        ModbusAddress.TryParse("HR:200#10", out var text, out _).ShouldBeTrue();
        text.Length.ShouldBe(10);
        text.RegisterCount(DataType.String).ShouldBe(10);
        ModbusAddress.TryParse("40001@cdab", out var ordered, out _).ShouldBeTrue();
        ordered.ByteOrder.ShouldBe(ModbusByteOrder.CDAB);
        ordered.ToString().ShouldBe("HR:0@CDAB");
        ordered.ModiconNumber().ShouldBe("400001");
    }

    [Theory]
    [InlineData("")]
    [InlineData("XX:1")]
    [InlineData("HR:70000")]
    [InlineData("40000")] // Modicon começa em 1
    [InlineData("HR:1.16")]
    [InlineData("CO:1.2")]
    [InlineData("HR:1#0")]
    [InlineData("HR:65535#2")]
    public void Rejects_InvalidAddresses_WithMessage(string text)
    {
        ModbusAddress.TryParse(text, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(DataType.Int16, 1)]
    [InlineData(DataType.Float32, 2)]
    [InlineData(DataType.UInt32, 2)]
    [InlineData(DataType.Float64, 4)]
    [InlineData(DataType.Int64, 4)]
    public void RegisterCount_FollowsDataType(DataType type, int count)
    {
        ModbusAddress.TryParse("HR:0", out var address, out _).ShouldBeTrue();
        address.RegisterCount(type).ShouldBe(count);
    }

    [Fact]
    public void Validator_RejectsIncompatibleTypesAndWritesOnReadOnlyAreas()
    {
        static Variable Var(string address, DataType type, bool write = false) =>
            new() { DeviceId = Guid.NewGuid(), Name = "V", Address = address, DataType = type, AllowWrite = write };

        VariableValidator.Validate(Var("HR:0", DataType.Float32), ProtocolType.ModbusTcp).ShouldBeEmpty();
        VariableValidator.Validate(Var("CO:0", DataType.Float32), ProtocolType.ModbusTcp).ShouldNotBeEmpty();
        VariableValidator.Validate(Var("HR:0.1", DataType.Int16), ProtocolType.ModbusTcp).ShouldNotBeEmpty();
        VariableValidator.Validate(Var("HR:0", DataType.String), ProtocolType.ModbusTcp).ShouldNotBeEmpty();
        VariableValidator.Validate(Var("IR:0", DataType.Int16, write: true), ProtocolType.ModbusRtu).ShouldNotBeEmpty();
        VariableValidator.Validate(Var("HR:0", DataType.DateTime), ProtocolType.ModbusTcp).ShouldNotBeEmpty();
        VariableValidator.Validate(Var("bobina 1", DataType.Boolean), ProtocolType.ModbusTcp).ShouldNotBeEmpty();
    }

    [Fact]
    public void DeviceValidator_ChecksModbusSettings()
    {
        var device = new Device
        {
            Name = "CLP",
            Protocol = ProtocolType.ModbusTcp,
            ConnectionSettingsJson = new ModbusDeviceSettings { Host = "", Port = 0, UnitId = 300 }.Write(),
        };
        DeviceValidator.Validate(device).Count().ShouldBe(3);

        device.Protocol = ProtocolType.ModbusRtu;
        device.ConnectionSettingsJson = new ModbusDeviceSettings { PortName = "COM3", BaudRate = 19200, UnitId = 0 }.Write();
        DeviceValidator.Validate(device).Single().Message.ShouldContain("1 e 247");

        device.ConnectionSettingsJson = "{ não é json";
        DeviceValidator.Validate(device).Single().Message.ShouldContain("corrompida");
    }

    [Fact]
    public void Settings_RoundTripAsJson_WithEnumsAsText()
    {
        var settings = new ModbusDeviceSettings { Host = "10.0.0.5", Port = 1502, UnitId = 7, ByteOrder = ModbusByteOrder.CDAB, Parity = SerialParity.Even, LogTraffic = true };
        var json = settings.Write();
        json.ShouldContain("\"CDAB\"");
        ModbusDeviceSettings.Read(json).ShouldBe(settings);
        settings.Describe(ProtocolType.ModbusTcp).ShouldBe("10.0.0.5:1502 · escravo 7");
    }
}

public class ModbusCodecTests
{
    private static ModbusAddress Hr(string text = "HR:0")
    {
        ModbusAddress.TryParse(text, out var address, out _).ShouldBeTrue();
        return address;
    }

    // 123.456f = 0x42F6E979 (bytes A=42 B=F6 C=E9 D=79)
    [Theory]
    [InlineData(ModbusByteOrder.ABCD, 0x42F6, 0xE979)]
    [InlineData(ModbusByteOrder.CDAB, 0xE979, 0x42F6)]
    [InlineData(ModbusByteOrder.BADC, 0xF642, 0x79E9)]
    [InlineData(ModbusByteOrder.DCBA, 0x79E9, 0xF642)]
    public void Float32_DecodesAndEncodes_InEveryByteOrder(ModbusByteOrder order, int r0, int r1)
    {
        ushort[] registers = [(ushort)r0, (ushort)r1];
        ModbusCodec.Decode(Hr(), DataType.Float32, registers, order).Number.ShouldBe(123.456, tolerance: 1e-4);
        ModbusCodec.Encode(Hr(), DataType.Float32, VariableValue.FromNumber(123.456), order).ShouldBe(registers);
    }

    [Theory]
    [InlineData(ModbusByteOrder.ABCD)]
    [InlineData(ModbusByteOrder.CDAB)]
    [InlineData(ModbusByteOrder.BADC)]
    [InlineData(ModbusByteOrder.DCBA)]
    public void Int64AndFloat64_RoundTrip(ModbusByteOrder order)
    {
        var big = ModbusCodec.Encode(Hr(), DataType.Int64, VariableValue.FromNumber(-1234567890123), order);
        big.Length.ShouldBe(4);
        ModbusCodec.Decode(Hr(), DataType.Int64, big, order).Number.ShouldBe(-1234567890123);

        var dbl = ModbusCodec.Encode(Hr(), DataType.Float64, VariableValue.FromNumber(Math.PI), order);
        ModbusCodec.Decode(Hr(), DataType.Float64, dbl, order).Number.ShouldBe(Math.PI);
    }

    [Fact]
    public void Int32_Abcd_IsBigEndianAcrossTwoRegisters()
    {
        ModbusCodec.Decode(Hr(), DataType.Int32, [0xFFFF, 0xFFFE], ModbusByteOrder.ABCD).Number.ShouldBe(-2);
        ModbusCodec.Decode(Hr(), DataType.UInt32, [0x0001, 0x0000], ModbusByteOrder.ABCD).Number.ShouldBe(65536);
        ModbusCodec.Decode(Hr(), DataType.UInt32, [0x0000, 0x0001], ModbusByteOrder.CDAB).Number.ShouldBe(65536);
    }

    [Fact]
    public void SixteenBitTypes_AndBits()
    {
        ModbusCodec.Decode(Hr(), DataType.Int16, [0xFF38], ModbusByteOrder.ABCD).Number.ShouldBe(-200);
        ModbusCodec.Decode(Hr(), DataType.UInt16, [0xFF38], ModbusByteOrder.ABCD).Number.ShouldBe(65336);
        ModbusCodec.Decode(Hr(), DataType.UInt16, [0x3412], ModbusByteOrder.BADC).Number.ShouldBe(0x1234);
        ModbusCodec.Decode(Hr(), DataType.Byte, [0x12AB], ModbusByteOrder.ABCD).Number.ShouldBe(0xAB);
        ModbusCodec.Decode(Hr("HR:0.2"), DataType.Boolean, [0b0100], ModbusByteOrder.ABCD).Boolean.ShouldBeTrue();
        ModbusCodec.Decode(Hr("HR:0.1"), DataType.Boolean, [0b0100], ModbusByteOrder.ABCD).Boolean.ShouldBeFalse();
        ModbusCodec.Decode(Hr(), DataType.Boolean, [7], ModbusByteOrder.ABCD).Boolean.ShouldBeTrue();
    }

    [Fact]
    public void Strings_HighByteFirst_TrimNulAndSpaces()
    {
        var address = Hr("HR:0#4");
        ushort[] registers = [0x4F4B, 0x2D31, 0x2000, 0x0000]; // "OK-1 "
        ModbusCodec.Decode(address, DataType.String, registers, ModbusByteOrder.ABCD).Text.ShouldBe("OK-1");
        ModbusCodec.Decode(address, DataType.String, [0x4B4F, 0x312D, 0, 0], ModbusByteOrder.BADC).Text.ShouldBe("OK-1");
        ModbusCodec.Encode(address, DataType.String, VariableValue.FromText("OK-1"), ModbusByteOrder.ABCD).ShouldBe([0x4F4B, 0x2D31, 0, 0]);
        Should.Throw<ArgumentException>(() => ModbusCodec.Encode(address, DataType.String, VariableValue.FromText("123456789"), ModbusByteOrder.ABCD));
    }
}

public class ModbusFramingTests
{
    [Fact]
    public void Crc16_MatchesSpecificationExample() =>
        // Exemplo clássico: 01 03 00 00 00 0A → CRC C5 CD (byte baixo primeiro)
        ModbusCrc.Compute([0x01, 0x03, 0x00, 0x00, 0x00, 0x0A]).ShouldBe((ushort)0xCDC5);

    [Fact]
    public void ReadRequest_IsFunctionStartCount() =>
        ModbusPdu.Read(ModbusFunction.ReadHoldingRegisters, 0x006B, 3).ShouldBe([0x03, 0x00, 0x6B, 0x00, 0x03]);

    [Fact]
    public void ExceptionResponse_BecomesModbusException_WithPortugueseMessage()
    {
        var request = ModbusPdu.Read(ModbusFunction.ReadHoldingRegisters, 0, 1);
        var ex = Should.Throw<ModbusException>(() => ModbusPdu.ParseRegisters(request, [0x83, 0x02], 1));
        ex.ExceptionCode.ShouldBe(ModbusException.IllegalDataAddress);
        ex.Message.ShouldContain("endereço inexistente");
    }

    [Fact]
    public void ParseBits_ReadsLsbFirst()
    {
        var request = ModbusPdu.Read(ModbusFunction.ReadCoils, 0, 10);
        ModbusPdu.ParseBits(request, [0x01, 0x02, 0b0000_0101, 0b0000_0010], 10)
            .ShouldBe([true, false, true, false, false, false, false, false, false, true]);
    }

    [Fact]
    public void TruncatedResponse_IsInvalidData()
    {
        var request = ModbusPdu.Read(ModbusFunction.ReadHoldingRegisters, 0, 2);
        Should.Throw<InvalidDataException>(() => ModbusPdu.ParseRegisters(request, [0x03, 0x04, 0x00, 0x01], 2));
    }

    [Fact]
    public void WriteMultipleRegisters_Layout() =>
        ModbusPdu.WriteMultipleRegisters(1, [0x000A, 0x0102]).ShouldBe([0x10, 0x00, 0x01, 0x00, 0x02, 0x04, 0x00, 0x0A, 0x01, 0x02]);

    [Fact]
    public void RtuResponseLength_DependsOnFunction()
    {
        ModbusRtuTransport.RemainingAfterFunction(0x83, () => throw new InvalidOperationException()).ShouldBe(3);
        ModbusRtuTransport.RemainingAfterFunction(0x03, () => 4).ShouldBe(6);
        ModbusRtuTransport.RemainingAfterFunction(0x06, () => throw new InvalidOperationException()).ShouldBe(6);
    }
}

public class ModbusReadPlannerTests
{
    private static ModbusPoint Point(string address, DataType type = DataType.UInt16)
    {
        ModbusAddress.TryParse(address, out var parsed, out _).ShouldBeTrue();
        var variable = new Variable { Name = address, Address = address, DataType = type };
        return new ModbusPoint(variable, parsed, parsed.RegisterCount(type), ModbusByteOrder.ABCD);
    }

    [Fact]
    public void ContiguousRegisters_BecomeOneRequest()
    {
        var blocks = ModbusReadPlanner.Plan([Point("HR:0"), Point("HR:1"), Point("HR:2", DataType.Float32)], 125, 0);
        var block = blocks.ShouldHaveSingleItem();
        block.Start.ShouldBe((ushort)0);
        block.Count.ShouldBe((ushort)4);
        block.Points.Count.ShouldBe(3);
    }

    [Fact]
    public void Gap_UpToMaxGap_IsReadTogether_LargerGapSplits()
    {
        ModbusReadPlanner.Plan([Point("HR:0"), Point("HR:5")], 125, 4).Count.ShouldBe(1);
        ModbusReadPlanner.Plan([Point("HR:0"), Point("HR:6")], 125, 4).Count.ShouldBe(2);
    }

    [Fact]
    public void AreasAreNeverMixed_AndLimitIsRespected()
    {
        var blocks = ModbusReadPlanner.Plan([Point("HR:0"), Point("IR:0"), Point("CO:0", DataType.Boolean), Point("CO:1", DataType.Boolean)], 125, 10);
        blocks.Count.ShouldBe(3);

        var many = Enumerable.Range(0, 30).Select(i => Point($"HR:{i * 4}", DataType.Float64)).ToList();
        var limited = ModbusReadPlanner.Plan(many, 50, 0);
        limited.ShouldAllBe(b => b.Count <= 50);
        limited.Sum(b => b.Points.Count).ShouldBe(30);
    }

    [Fact]
    public void OverlappingVariables_ShareTheBlock()
    {
        // Mesmo registrador lido como inteiro e como bit.
        var block = ModbusReadPlanner.Plan([Point("HR:10"), Point("HR:10.4", DataType.Boolean)], 125, 0).ShouldHaveSingleItem();
        block.Count.ShouldBe((ushort)1);
        block.Points.Count.ShouldBe(2);
    }
}

public class WriteConversionTests
{
    [Fact]
    public void ToRaw_InvertsFactorOffset_AndChecksRange()
    {
        var variable = new Variable { DataType = DataType.Int16, ScalingMode = ScalingMode.FactorOffset, Factor = 0.1, Offset = 0 };
        var (raw, error) = ValueConverter.ToRaw(variable, VariableValue.FromNumber(25.3));
        error.ShouldBeNull();
        raw.Number.ShouldBe(253);

        ValueConverter.ToRaw(variable, VariableValue.FromNumber(5000)).Error.ShouldNotBeNull(); // 50000 não cabe em Int16
    }

    [Fact]
    public void ToRaw_InvertsLinear()
    {
        var variable = new Variable { DataType = DataType.UInt16, ScalingMode = ScalingMode.Linear, RawMin = 0, RawMax = 27648, EngineeringMin = 0, EngineeringMax = 100 };
        ValueConverter.ToRaw(variable, VariableValue.FromNumber(50)).Raw.Number.ShouldBe(13824);
    }

    [Fact]
    public void ToRaw_Boolean_AndDateTimeRejected()
    {
        ValueConverter.ToRaw(new Variable { DataType = DataType.Boolean }, VariableValue.FromBoolean(true)).Raw.Boolean.ShouldBeTrue();
        ValueConverter.ToRaw(new Variable { DataType = DataType.DateTime }, VariableValue.FromNumber(1)).Error.ShouldNotBeNull();
    }
}
