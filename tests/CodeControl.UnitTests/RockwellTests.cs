using CodeControl.Core.Devices;
using CodeControl.Core.Rockwell;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Protocols.Rockwell;
using libplctag;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeControl.UnitTests;

public sealed class RockwellTests
{
    [Theory]
    [InlineData("Velocidade", "Velocidade", null)]
    [InlineData(" Contagem[ 3 ] ", "Contagem[3]", null)]
    [InlineData("Matriz[1,2]", "Matriz[1,2]", null)]
    [InlineData("Motor.Corrente", "Motor.Corrente", null)]
    [InlineData("Program:Principal.Nivel", "Program:Principal.Nivel", null)]
    [InlineData("Status.5", "Status", 5)]
    [InlineData("Dados[2].31", "Dados[2]", 31)]
    [InlineData("Program:Linha_1.Motores[4].Estado.0", "Program:Linha_1.Motores[4].Estado", 0)]
    public void TagAddress_ParsesLogixSyntax(string text, string tag, int? bit)
    {
        RockwellTagAddress.TryParse(text, out var address, out var error).ShouldBeTrue(error);
        address.TagName.ShouldBe(tag);
        address.Bit.ShouldBe(bit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1Tag")]
    [InlineData("Tag[")]
    [InlineData("Tag[a]")]
    [InlineData("Tag[1,2,3,4]")]
    [InlineData("Tag.64")]
    [InlineData("Tag.5.Campo")]
    [InlineData("Tag Nome")]
    [InlineData("Program:.Tag")]
    [InlineData("Program:Main")]
    [InlineData("Tag&name=x")]
    public void TagAddress_RejectsInvalidSyntax(string text)
    {
        RockwellTagAddress.TryParse(text, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Validators_CheckTagTypeAndBitWrites()
    {
        var bitVariable = new Variable { Name = "b", Address = "Status.3", DataType = DataType.Int32 };
        VariableValidator.Validate(bitVariable, ProtocolType.EtherNetIp).ShouldContain(e => e.Field == nameof(Variable.DataType));

        var bitWrite = new Variable { Name = "b", Address = "Status.3", DataType = DataType.Boolean, AllowWrite = true };
        VariableValidator.Validate(bitWrite, ProtocolType.EtherNetIp).ShouldContain(e => e.Field == nameof(Variable.AllowWrite));

        var ok = new Variable { DeviceId = Guid.NewGuid(), Name = "v", Address = "Program:Main.Speed", DataType = DataType.Float32 };
        VariableValidator.Validate(ok, ProtocolType.EtherNetIp).ShouldBeEmpty();

        var device = new Device { Name = "CLP", Protocol = ProtocolType.EtherNetIp, ConnectionSettingsJson = new RockwellDeviceSettings { Host = "10.0.0.5", Path = "1,x" }.Write() };
        DeviceValidator.Validate(device).ShouldContain(e => e.Field == "Rockwell.Path");
        device.ConnectionSettingsJson = new RockwellDeviceSettings { Host = "10.0.0.5", Family = RockwellPlcFamily.Micro800, Path = string.Empty }.Write();
        DeviceValidator.Validate(device).ShouldBeEmpty();
    }

    [Fact]
    public void Settings_RoundTripAndDescribe()
    {
        var settings = new RockwellDeviceSettings { Host = "192.168.1.50", Family = RockwellPlcFamily.ControlLogix, Path = "1,2" };
        var back = RockwellDeviceSettings.Read(settings.Write());
        back.ShouldBe(settings);
        back.Describe().ShouldBe("ControlLogix · 192.168.1.50 · caminho 1,2");
        new RockwellDeviceSettings { Host = "plc", Port = 2222, Family = RockwellPlcFamily.Micro800 }.Describe().ShouldBe("Micro800 · plc:2222");
    }

    [Fact]
    public void Codec_DecodesLittleEndianAndBits()
    {
        Decode(DataType.Int32, null, [0x2A, 0, 0, 0]).Number.ShouldBe(42);
        Decode(DataType.Int16, null, [0xFF, 0xFF]).Number.ShouldBe(-1);
        Decode(DataType.UInt16, null, [0xFF, 0xFF]).Number.ShouldBe(65535);
        Decode(DataType.Float32, null, BitConverter.GetBytes(12.5f)).Number.ShouldBe(12.5);
        Decode(DataType.Float64, null, BitConverter.GetBytes(-3.25)).Number.ShouldBe(-3.25);
        Decode(DataType.Boolean, null, [1]).Boolean.ShouldBeTrue();
        Decode(DataType.Boolean, 5, [0x20, 0, 0, 0]).Boolean.ShouldBeTrue();
        Decode(DataType.Boolean, 4, [0x20, 0, 0, 0]).Boolean.ShouldBeFalse();
        Decode(DataType.Boolean, 33, [0, 0, 0, 0, 2, 0, 0, 0]).Boolean.ShouldBeTrue();

        LogixCodec.TryDecode(DataType.Int32, null, [1, 2], out _, out var shortError).ShouldBeFalse();
        shortError.ShouldContain("DINT");
        LogixCodec.TryDecode(DataType.Boolean, 9, [1], out _, out _).ShouldBeFalse();

        LogixCodec.Encode(DataType.Int32, VariableValue.FromNumber(-2), 4).ShouldBe(new byte[] { 0xFE, 0xFF, 0xFF, 0xFF });
        LogixCodec.Encode(DataType.Boolean, VariableValue.FromBoolean(true), 1).ShouldBe(new byte[] { 1 });
        Should.Throw<OverflowException>(() => LogixCodec.Encode(DataType.Int16, VariableValue.FromNumber(40000), 2));
        Should.Throw<InvalidOperationException>(() => LogixCodec.Encode(DataType.Float64, VariableValue.FromNumber(1), 4));

        static VariableValue Decode(DataType type, int? bit, byte[] data)
        {
            LogixCodec.TryDecode(type, bit, data, out var value, out var error).ShouldBeTrue(error);
            return value;
        }
    }

    [Fact]
    public async Task Driver_MarksOnlyTheMissingTagBad_AndReusesOpenTags()
    {
        var plc = new FakePlc();
        plc.Tags["Speed"] = BitConverter.GetBytes(7.5f);
        plc.Tags["Count"] = [5, 0, 0, 0];
        await using var driver = CreateDriver(plc);
        await driver.ConnectAsync(CancellationToken.None);
        Variable[] variables =
        [
            new() { Name = "a", Address = "Speed", DataType = DataType.Float32 },
            new() { Name = "b", Address = "Count.2", DataType = DataType.Boolean },
            new() { Name = "c", Address = "Missing", DataType = DataType.Int32 },
            new() { Name = "d", Address = "inválido!", DataType = DataType.Int32 },
        ];

        var first = await driver.ReadAsync(variables, CancellationToken.None);
        first[0].RawValue.Number.ShouldBe(7.5);
        first[0].Quality.ShouldBe(DataQuality.Good);
        first[1].RawValue.Boolean.ShouldBeTrue();
        first[2].Quality.ShouldBe(DataQuality.Bad);
        first[2].Error!.ShouldContain("não encontrada");
        first[3].Quality.ShouldBe(DataQuality.Bad);

        plc.Tags["Count"] = [0, 0, 0, 0];
        var second = await driver.ReadAsync(variables, CancellationToken.None);
        second[1].RawValue.Boolean.ShouldBeFalse();
        plc.Initializations["Speed"].ShouldBe(1);
        driver.Traffic.Exceptions.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Driver_ThrowsForReconnect_WhenNoTagAnswers()
    {
        var plc = new FakePlc { Offline = true };
        plc.Tags["Speed"] = BitConverter.GetBytes(1f);
        await using var driver = CreateDriver(plc);
        await driver.ConnectAsync(CancellationToken.None);
        var error = await Should.ThrowAsync<IOException>(() => driver.ReadAsync([new Variable { Name = "a", Address = "Speed", DataType = DataType.Float32 }], CancellationToken.None));
        error.Message.ShouldContain("tempo limite");
        driver.IsConnected.ShouldBeFalse();
    }

    [Fact]
    public async Task Driver_WritesWholeTag_AndRefusesBitWrites()
    {
        var plc = new FakePlc();
        plc.Tags["Setpoint"] = [0, 0, 0, 0];
        await using var driver = CreateDriver(plc);
        await driver.ConnectAsync(CancellationToken.None);
        await driver.WriteAsync(new Variable { Name = "s", Address = "Setpoint", DataType = DataType.Int32, AllowWrite = true }, VariableValue.FromNumber(1234), CancellationToken.None);
        BitConverter.ToInt32(plc.Tags["Setpoint"]).ShouldBe(1234);
        await Should.ThrowAsync<NotSupportedException>(() => driver.WriteAsync(new Variable { Name = "b", Address = "Setpoint.1", DataType = DataType.Boolean }, VariableValue.FromBoolean(true), CancellationToken.None));
    }

    private static RockwellDriver CreateDriver(FakePlc plc) =>
        new(new Device { Name = "CLP teste", Protocol = ProtocolType.EtherNetIp, TimeoutMs = 1000 }, new RockwellDeviceSettings(), plc, TimeProvider.System, NullLogger<RockwellDriver>.Instance)
        {
            ConnectProbe = _ => Task.CompletedTask,
        };

    private sealed class FakePlc : ILogixTagFactory
    {
        public Dictionary<string, byte[]> Tags { get; } = [];

        public Dictionary<string, int> Initializations { get; } = [];

        public bool Offline { get; set; }

        public ILogixTag Create(RockwellDeviceSettings settings, string tagName, TimeSpan timeout) => new FakeTag(this, tagName);

        private sealed class FakeTag(FakePlc plc, string name) : ILogixTag
        {
            private byte[] _buffer = [];

            public Task InitializeAsync(CancellationToken ct)
            {
                if (plc.Offline)
                {
                    throw new LibPlcTagException(Status.ErrorTimeout);
                }

                if (!plc.Tags.TryGetValue(name, out var data))
                {
                    throw new LibPlcTagException(Status.ErrorNotFound);
                }

                plc.Initializations[name] = plc.Initializations.GetValueOrDefault(name) + 1;
                _buffer = [.. data];
                return Task.CompletedTask;
            }

            public Task ReadAsync(CancellationToken ct)
            {
                _buffer = [.. plc.Tags[name]];
                return Task.CompletedTask;
            }

            public Task WriteAsync(CancellationToken ct)
            {
                plc.Tags[name] = [.. _buffer];
                return Task.CompletedTask;
            }

            public byte[] GetBuffer() => [.. _buffer];

            public void SetBuffer(byte[] data) => _buffer = [.. data];

            public string GetString() => System.Text.Encoding.ASCII.GetString(_buffer);

            public void SetString(string value) => _buffer = System.Text.Encoding.ASCII.GetBytes(value);

            public void Dispose()
            {
            }
        }
    }
}
