using CodeControl.Contracts;

namespace CodeControl.Desktop.Services;

/// <summary>
/// Guarda os últimos N pontos de indicadores do motor (amostrados 1×/s pela janela principal),
/// para os gráficos do painel. Memória fixa: buffer circular.
/// </summary>
public sealed class RuntimeTrend
{
    public const int Capacity = 120;

    private readonly Queue<double> _rate = new(Capacity);
    private readonly Queue<double> _errors = new(Capacity);
    private long _lastErrors = -1;

    public event EventHandler? Updated;

    public IReadOnlyList<double> ReadsPerSecond => [.. _rate];

    public IReadOnlyList<double> ErrorsPerSample => [.. _errors];

    public void Sample(RuntimeStatistics stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        Push(_rate, stats.ReadsPerSecond);
        var errorsDelta = _lastErrors < 0 ? 0 : Math.Max(0, stats.TotalErrors - _lastErrors);
        _lastErrors = stats.TotalErrors;
        Push(_errors, errorsDelta);
        Updated?.Invoke(this, EventArgs.Empty);
    }

    private static void Push(Queue<double> queue, double value)
    {
        if (queue.Count >= Capacity)
        {
            queue.Dequeue();
        }

        queue.Enqueue(value);
    }
}
