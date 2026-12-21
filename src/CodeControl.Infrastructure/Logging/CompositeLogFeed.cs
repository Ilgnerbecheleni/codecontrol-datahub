using CodeControl.Contracts;

namespace CodeControl.Infrastructure.Logging;

/// <summary>
/// Junta várias fontes de log (a da interface e a do serviço) num único painel, renumerando as
/// linhas para que a ordenação por sequência continue válida.
/// </summary>
public sealed class CompositeLogFeed : ILogFeed
{
    private readonly ILogFeed[] _feeds;
    private long _sequence;

    public CompositeLogFeed(params ILogFeed[] feeds)
    {
        _feeds = feeds;
        foreach (var feed in feeds)
        {
            feed.EntryAdded += (_, e) => EntryAdded?.Invoke(this, Renumber(e));
        }
    }

    public event EventHandler<LogEntry>? EntryAdded;

    public IReadOnlyList<LogEntry> Snapshot() =>
        [.. _feeds.SelectMany(f => f.Snapshot()).OrderBy(e => e.Timestamp).Select(Renumber)];

    private LogEntry Renumber(LogEntry entry) => entry with { Sequence = Interlocked.Increment(ref _sequence) };
}
