using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using CodeControl.Runtime.Engine;

namespace CodeControl.UnitTests;

public class EngineeringScalingTests
{
    [Fact]
    public void FactorOffset_AppliesRawTimesFactorPlusOffset() =>
        EngineeringScaling.ApplyFactorOffset(100, 0.1, -5).ShouldBe(5, tolerance: 1e-9);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(13824, 50)]
    [InlineData(27648, 100)]
    public void Linear_MapsSiemensAnalogRangeToPercent(double raw, double expected) =>
        EngineeringScaling.ApplyLinear(raw, 0, 27648, 0, 100).ShouldBe(expected, tolerance: 1e-9);

    [Fact]
    public void Linear_OutsideRawRange_IsNotClamped() =>
        EngineeringScaling.ApplyLinear(30000, 0, 27648, 0, 100).ShouldBeGreaterThan(100);

    [Fact]
    public void Linear_WithZeroRawSpan_Throws() =>
        Should.Throw<ArgumentException>(() => EngineeringScaling.ApplyLinear(1, 5, 5, 0, 100));

    [Fact]
    public void Apply_UsesVariableMode()
    {
        var variable = new Variable { ScalingMode = ScalingMode.Linear, RawMin = 4, RawMax = 20, EngineeringMin = 0, EngineeringMax = 10 };
        EngineeringScaling.Apply(variable, 12).ShouldBe(5, tolerance: 1e-9);
        variable.ScalingMode = ScalingMode.None;
        EngineeringScaling.Apply(variable, 12).ShouldBe(12);
    }
}

public class ValueConverterTests
{
    private static DriverReadResult Raw(Variable v, double value) => new(v.Id, VariableValue.FromNumber(value), DataQuality.Good);

    [Fact]
    public void Numeric_AppliesScalingAndKeepsRaw()
    {
        var v = new Variable { DataType = DataType.Int16, ScalingMode = ScalingMode.FactorOffset, Factor = 0.1, Offset = 0 };
        var result = ValueConverter.Convert(v, Raw(v, 2505));
        result.Quality.ShouldBe(DataQuality.Good);
        result.Raw.ShouldBe(2505);
        result.Value.Number.ShouldBe(250.5, tolerance: 1e-9);
    }

    [Fact]
    public void Integer_IsRoundedBeforeScaling()
    {
        var v = new Variable { DataType = DataType.UInt16 };
        ValueConverter.Convert(v, Raw(v, 41.6)).Value.Number.ShouldBe(42);
    }

    [Theory]
    [InlineData(DataType.Int16, 40000)]
    [InlineData(DataType.UInt16, -1)]
    [InlineData(DataType.Byte, 256)]
    public void OutOfTypeRange_IsBad(DataType type, double raw)
    {
        var v = new Variable { DataType = type };
        var result = ValueConverter.Convert(v, Raw(v, raw));
        result.Quality.ShouldBe(DataQuality.Bad);
        result.Value.HasValue.ShouldBeFalse();
    }

    [Fact]
    public void Boolean_FromNumber()
    {
        var v = new Variable { DataType = DataType.Boolean };
        ValueConverter.Convert(v, Raw(v, 1)).Value.Boolean.ShouldBeTrue();
        ValueConverter.Convert(v, Raw(v, 0)).Value.Boolean.ShouldBeFalse();
    }

    [Fact]
    public void FailedRead_KeepsQualityAndError()
    {
        var v = new Variable();
        var result = ValueConverter.Convert(v, DriverReadResult.Failed(v.Id, "falhou", DataQuality.Disconnected));
        result.Quality.ShouldBe(DataQuality.Disconnected);
        result.Error.ShouldBe("falhou");
    }
}
