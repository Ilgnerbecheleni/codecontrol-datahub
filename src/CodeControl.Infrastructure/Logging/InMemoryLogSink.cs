using CodeControl.Contracts;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace CodeControl.Infrastructure.Logging;

/// <summary>
/// Sink do Serilog que mantém as últimas N linhas em memória (buffer circular) e avisa os assinantes.
/// Alimenta o painel de logs em tempo real. Memória limitada: nunca cresce além de <see cref="Capacity"/>.
/// </summary>
public sealed class InMemoryLogSink(int capacity = 2000) : ILogEventSink, ILogFeed
{
    // ":l" escreve textos sem aspas (o próprio modelo da mensagem já decide se quer aspas).
    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}", System.Globalization.CultureInfo.CurrentCulture);

    private readonly Queue<LogEntry> _entries = new(capacity);
    private readonly Lock _gate = new();
    private long _sequence;

    public event EventHandler<LogEntry>? EntryAdded;

    public int Capacity => capacity;

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        var category = logEvent.Properties.TryGetValue("SourceContext", out var ctx) && ctx is ScalarValue { Value: string s }
            ? ShortCategory(s)
            : "Sistema";
        var entry = new LogEntry(
            Interlocked.Increment(ref _sequence),
            logEvent.Timestamp,
            Map(logEvent.Level),
            category,
            RenderMessage(logEvent),
            logEvent.Exception?.ToString());

        lock (_gate)
        {
            if (_entries.Count >= capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }

        EntryAdded?.Invoke(this, entry);
    }

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>"CodeControl.Runtime.Engine.DeviceWorker" vira "Runtime".</summary>
    private static string ShortCategory(string sourceContext)
    {
        var parts = sourceContext.Split('.');
        return parts.Length >= 2 && parts[0] == "CodeControl" ? parts[1] : parts[^1];
    }

    private static LogSeverity Map(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose or LogEventLevel.Debug => LogSeverity.Debug,
        LogEventLevel.Information => LogSeverity.Information,
        LogEventLevel.Warning => LogSeverity.Warning,
        LogEventLevel.Error => LogSeverity.Error,
        _ => LogSeverity.Critical,
    };

    private static string RenderMessage(LogEvent logEvent)
    {
        using var writer = new StringWriter(System.Globalization.CultureInfo.CurrentCulture);
        MessageFormatter.Format(logEvent, writer);
        return writer.ToString();
    }
}
