namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>
/// Backoff exponencial com teto e jitter: base × 2^(tentativa−1), limitado ao máximo,
/// variando ±JitterRatio. Random é injetável para os testes serem determinísticos.
/// </summary>
public sealed class BackoffPolicy(AcquisitionOptions options, Func<double>? random = null)
{
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    public int MaxAttempts => options.MaxReconnectAttempts;

    public TimeSpan Cooldown => options.FaultedCooldown;

    public TimeSpan GetDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var exponent = Math.Min(attempt - 1, 30); // evita overflow
        var baseMs = options.ReconnectBaseDelay.TotalMilliseconds * Math.Pow(2, exponent);
        var cappedMs = Math.Min(baseMs, options.ReconnectMaxDelay.TotalMilliseconds);
        var jitter = 1 + (((_random() * 2) - 1) * options.JitterRatio);
        return TimeSpan.FromMilliseconds(cappedMs * jitter);
    }
}
