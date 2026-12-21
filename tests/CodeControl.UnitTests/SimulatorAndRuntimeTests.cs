using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Infrastructure.Security;
using CodeControl.Runtime.Engine;
using CodeControl.Runtime.Simulator;

namespace CodeControl.UnitTests;

public class SignalGeneratorTests
{
    private static readonly Random Seeded = new(42);

    [Fact]
    public void Sine_StaysWithinRange_AndHitsMidpointAtStart()
    {
        var s = new SimulatorSignalSettings(SimulatorSignalType.Sine, 0, 100, 10);
        SignalGenerator.Generate(s, 0, 0, Seeded).ShouldBe(50, tolerance: 1e-9);
        SignalGenerator.Generate(s, 2.5, 0, Seeded).ShouldBe(100, tolerance: 1e-9);
        for (var t = 0.0; t < 20; t += 0.37)
        {
            SignalGenerator.Generate(s, t, 0, Seeded).ShouldBeInRange(0, 100);
        }
    }

    [Fact]
    public void Ramp_GrowsLinearlyAndRestarts()
    {
        var s = new SimulatorSignalSettings(SimulatorSignalType.Ramp, 0, 10, 10);
        SignalGenerator.Generate(s, 5, 0, Seeded).ShouldBe(5, tolerance: 1e-9);
        SignalGenerator.Generate(s, 12, 0, Seeded).ShouldBe(2, tolerance: 1e-9);
    }

    [Fact]
    public void Pulse_AlternatesBetweenMaxAndMin()
    {
        var s = new SimulatorSignalSettings(SimulatorSignalType.Pulse, 0, 1, 2);
        SignalGenerator.Generate(s, 0.5, 0, Seeded).ShouldBe(1);
        SignalGenerator.Generate(s, 1.5, 0, Seeded).ShouldBe(0);
    }

    [Fact]
    public void Counter_WrapsAtMaximum()
    {
        var s = new SimulatorSignalSettings(SimulatorSignalType.Counter, 0, 3);
        Enumerable.Range(0, 6).Select(i => SignalGenerator.Generate(s, 0, i, Seeded)).ShouldBe([0, 1, 2, 3, 0, 1]);
    }

    [Fact]
    public void Random_StaysWithinRange()
    {
        var s = new SimulatorSignalSettings(SimulatorSignalType.Random, -5, 5);
        for (var i = 0; i < 200; i++)
        {
            SignalGenerator.Generate(s, i, i, Seeded).ShouldBeInRange(-5, 5);
        }
    }

    [Fact]
    public async Task Driver_ProducesGoodRawValues_AndSimulatesReadFailures()
    {
        var driver = new SimulatorDriver(new SimulatorDeviceSettings(), TimeProvider.System, new Random(1));
        await driver.ConnectAsync(CancellationToken.None);
        var good = new Variable { Simulation = new SimulatorSignalSettings(SimulatorSignalType.Constant, 7, 7) };
        var failing = new Variable { Simulation = new SimulatorSignalSettings(FailureRatePercent: 100) };

        var results = await driver.ReadAsync([good, failing], CancellationToken.None);

        results[0].Quality.ShouldBe(DataQuality.Good);
        results[0].RawValue.Number.ShouldBe(7);
        results[1].Quality.ShouldBe(DataQuality.Bad);
    }

    [Fact]
    public async Task Driver_WithFullCommunicationFailure_Throws()
    {
        var driver = new SimulatorDriver(new SimulatorDeviceSettings(CommunicationFailureRatePercent: 100), TimeProvider.System, new Random(1));
        await driver.ConnectAsync(CancellationToken.None);
        await Should.ThrowAsync<IOException>(() => driver.ReadAsync([new Variable()], CancellationToken.None));
        driver.IsConnected.ShouldBeFalse();
    }
}

public class BackoffPolicyTests
{
    [Fact]
    public void Delay_GrowsExponentially_UpToTheCap()
    {
        var policy = new BackoffPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), jitterRatio: 0, random: () => 0.5);
        policy.GetDelay(1).ShouldBe(TimeSpan.FromSeconds(1));
        policy.GetDelay(2).ShouldBe(TimeSpan.FromSeconds(2));
        policy.GetDelay(3).ShouldBe(TimeSpan.FromSeconds(4));
        policy.GetDelay(10).ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Jitter_StaysWithinRatio()
    {
        var low = new BackoffPolicy(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), 0.2, () => 0);
        var high = new BackoffPolicy(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), 0.2, () => 1);
        low.GetDelay(1).TotalSeconds.ShouldBe(8, tolerance: 1e-9);
        high.GetDelay(1).TotalSeconds.ShouldBe(12, tolerance: 1e-9);
    }
}

public class PasswordHasherTests
{
    private readonly Pbkdf2PasswordHasher _hasher = new(iterations: 1_000);

    [Fact]
    public void Verify_AcceptsCorrectPassword_AndRejectsWrongOne()
    {
        var hash = _hasher.Hash("Industria2026");
        hash.ShouldStartWith("PBKDF2-SHA256$1000$");
        hash.ShouldNotContain("Industria2026");
        _hasher.Verify("Industria2026", hash).ShouldBeTrue();
        _hasher.Verify("industria2026", hash).ShouldBeFalse();
    }

    [Fact]
    public void SamePassword_ProducesDifferentHashes() =>
        _hasher.Hash("Industria2026").ShouldNotBe(_hasher.Hash("Industria2026"));

    [Theory]
    [InlineData("")]
    [InlineData("texto-qualquer")]
    [InlineData("PBKDF2-SHA256$abc$xx$yy")]
    [InlineData("PBKDF2-SHA256$1000$###$###")]
    public void Verify_WithMalformedHash_ReturnsFalse(string hash) =>
        _hasher.Verify("Industria2026", hash).ShouldBeFalse();

    [Fact]
    public void Verify_UsesIterationsStoredInHash()
    {
        var hash = new Pbkdf2PasswordHasher(2_000).Hash("Industria2026");
        _hasher.Verify("Industria2026", hash).ShouldBeTrue();
    }
}
