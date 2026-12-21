using CodeControl.DataHub.Application.Acquisition;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Acquisition;

public class BackoffPolicyTests
{
    private static readonly AcquisitionOptions Options = new()
    {
        ReconnectBaseDelay = TimeSpan.FromSeconds(1),
        ReconnectMaxDelay = TimeSpan.FromSeconds(10),
        JitterRatio = 0.2,
    };

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 10)] // teto
    [InlineData(50, 10)] // sem overflow
    public void Delay_GrowsExponentiallyUpToMax(int attempt, double expectedSeconds)
    {
        var policy = new BackoffPolicy(Options, random: () => 0.5); // 0.5 = jitter neutro

        policy.GetDelay(attempt).TotalSeconds.ShouldBe(expectedSeconds, tolerance: 1e-9);
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(1.0, 1.2)]
    public void Delay_JitterStaysWithinRatio(double random, double expectedFactor)
    {
        var policy = new BackoffPolicy(Options, random: () => random);

        policy.GetDelay(3).TotalSeconds.ShouldBe(4 * expectedFactor, tolerance: 1e-9);
    }

    [Fact]
    public void Delay_RejectsAttemptZero() =>
        Should.Throw<ArgumentOutOfRangeException>(() => new BackoffPolicy(Options).GetDelay(0));
}
