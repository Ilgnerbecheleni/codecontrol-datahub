using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Application.Hub;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Hub;

public class ReadingNormalizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Numeric_AppliesScaleAndOffset()
    {
        var reading = Normalize(DataType.Int16, ReadingValue.FromNumber(500), Scaling.Create(0.1, -40).Value);

        reading.Quality.ShouldBe(Quality.Good);
        reading.Value.Number!.Value.ShouldBe(10, tolerance: 1e-9);
        reading.ReceivedAt.ShouldBe(Now);
    }

    [Theory]
    [InlineData(DataType.Int16, 40_000)]   // fora da faixa
    [InlineData(DataType.UInt16, -1)]
    [InlineData(DataType.Int32, 1.5)]      // inteiro não aceita fração
    public void Integer_OutOfRangeOrFractional_IsBad(DataType type, double raw) =>
        Normalize(type, ReadingValue.FromNumber(raw)).Quality.ShouldBe(Quality.Bad);

    [Fact]
    public void Float32_ParsesInvariantText()
    {
        var reading = Normalize(DataType.Float32, ReadingValue.FromText("12.5"));

        reading.Value.Number.ShouldBe(12.5);
    }

    [Fact]
    public void Float32_GarbageText_IsBad() =>
        Normalize(DataType.Float32, ReadingValue.FromText("abc")).Quality.ShouldBe(Quality.Bad);

    [Theory]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("TRUE", true)]
    public void Bool_AcceptsCommonTextForms(string text, bool expected) =>
        Normalize(DataType.Bool, ReadingValue.FromText(text)).Value.Bool.ShouldBe(expected);

    [Fact]
    public void String_ConvertsAnyValueToText() =>
        Normalize(DataType.String, ReadingValue.FromNumber(42)).Value.Text.ShouldBe("42");

    [Fact]
    public void NonGoodRaw_KeepsQualityWithoutValue()
    {
        var variable = Var(DataType.Float32);
        var raw = RawReading.Failed(variable.Id, Quality.Timeout);

        var reading = ReadingNormalizer.Normalize(Device(variable), variable, raw, Now);

        reading.Quality.ShouldBe(Quality.Timeout);
        reading.Value.Kind.ShouldBe(ValueKind.None);
    }

    [Fact]
    public void SourceTimestamp_IsPreserved()
    {
        var variable = Var(DataType.Float32);
        var source = Now.AddSeconds(-3);

        var reading = ReadingNormalizer.Normalize(
            Device(variable), variable, new RawReading(variable.Id, ReadingValue.FromNumber(1), Quality.Good, source), Now);

        reading.SourceTimestamp.ShouldBe(source);
    }

    private static Reading Normalize(DataType type, ReadingValue raw, Scaling? scaling = null)
    {
        var variable = Var(type, scaling);
        return ReadingNormalizer.Normalize(Device(variable), variable, new RawReading(variable.Id, raw, Quality.Good), Now);
    }

    internal static VariableSnapshot Var(DataType type, Scaling? scaling = null) =>
        new(VariableId.New(), type.ToString(), type, MqttTopicAddress.Create("a/b").Value, AccessMode.Read, scaling ?? Scaling.Identity);

    internal static DeviceSnapshot Device(params VariableSnapshot[] variables) =>
        new(DeviceId.New(), "d", ProtocolType.Mqtt, TimeSpan.FromSeconds(1), MqttConnectionSettings.Create("broker").Value, variables);
}
