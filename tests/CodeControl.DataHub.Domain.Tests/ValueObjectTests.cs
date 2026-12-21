using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Shouldly;

namespace CodeControl.DataHub.Domain.Tests;

public class ValueObjectTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(double.NaN, 0)]
    [InlineData(1, double.PositiveInfinity)]
    public void Scaling_RejectsZeroOrNonFinite(double factor, double offset) =>
        Scaling.Create(factor, offset).IsFailure.ShouldBeTrue();

    [Fact]
    public void Scaling_ReverseUndoesApply()
    {
        var scaling = Scaling.Create(0.25, 10).Value;

        scaling.Reverse(scaling.Apply(123)).ShouldBe(123, tolerance: 1e-9);
    }

    [Theory]
    [InlineData("planta/+/temp")]
    [InlineData("planta/#")]
    [InlineData("   ")]
    public void MqttTopic_RejectsWildcardsAndEmpty(string topic) =>
        MqttTopicAddress.Create(topic).IsFailure.ShouldBeTrue();

    [Theory]
    [InlineData("data.temperature", true)]
    [InlineData("values[0].v", true)]
    [InlineData("data..x", false)]
    [InlineData("$.data", false)]
    public void MqttTopic_ValidatesJsonPath(string path, bool expected) =>
        MqttTopicAddress.Create("planta/s1", path).IsSuccess.ShouldBe(expected);

    [Theory]
    [InlineData("", 502, 1)]
    [InlineData("host com espaco", 502, 1)]
    [InlineData("10.0.0.1", 0, 1)]
    [InlineData("10.0.0.1", 502, 300)]
    public void ModbusConnection_RejectsInvalid(string host, int port, int unitId) =>
        ModbusTcpConnectionSettings.Create(host, port, unitId).IsFailure.ShouldBeTrue();

    [Fact]
    public void ModbusConnection_DefaultsAreSensible()
    {
        var settings = ModbusTcpConnectionSettings.Create("plc.local").Value;

        settings.Port.ShouldBe(502);
        settings.Timeout.ShouldBe(TimeSpan.FromSeconds(1));
        settings.DefaultFunction.ShouldBe(ModbusFunction.HoldingRegisters);
    }

    [Theory]
    [InlineData("MQTT_PLANTA1_PASSWORD", true)]
    [InlineData("Mqtt:Planta1:Password", true)]
    [InlineData("minha senha 123!", false)]
    public void CredentialRef_AcceptsOnlySecretNames(string secretName, bool expected) =>
        CredentialRef.Create("datahub", secretName).IsSuccess.ShouldBe(expected);

    [Fact]
    public void ReadingValue_ExposesOnlyItsKind()
    {
        var value = ReadingValue.FromNumber(12.5);

        value.Kind.ShouldBe(ValueKind.Number);
        value.Number.ShouldBe(12.5);
        value.Bool.ShouldBeNull();
        value.ToString().ShouldBe("12.5");
    }

    [Theory]
    [InlineData(DataType.Int16, null, 1)]
    [InlineData(DataType.Float32, null, 2)]
    [InlineData(DataType.String, 5, 3)]
    public void DataType_RegisterCount(DataType type, int? length, int expected) =>
        type.RegisterCount(length).ShouldBe(expected);
}
