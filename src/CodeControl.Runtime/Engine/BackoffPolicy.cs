namespace CodeControl.Runtime.Engine;

/// <summary>
/// Espera progressiva entre reconexões: base × 2^(tentativa−1), limitada ao teto e com ±20 % de variação aleatória
/// (jitter), para que vários dispositivos não tentem reconectar no mesmo instante.
/// </summary>
public sealed class BackoffPolicy(TimeSpan baseDelay, TimeSpan maxDelay, double jitterRatio = 0.2, Func<double>? random = null)
{
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    public TimeSpan GetDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var exponent = Math.Min(attempt - 1, 20);
        var ms = Math.Min(baseDelay.TotalMilliseconds * Math.Pow(2, exponent), maxDelay.TotalMilliseconds);
        var jitter = 1 + (((_random() * 2) - 1) * jitterRatio);
        return TimeSpan.FromMilliseconds(ms * jitter);
    }
}
