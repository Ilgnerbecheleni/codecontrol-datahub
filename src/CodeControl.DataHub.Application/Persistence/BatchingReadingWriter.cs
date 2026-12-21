using System.Threading.Channels;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Readings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeControl.DataHub.Application.Persistence;

/// <summary>
/// Consumidor de persistência: acumula leituras do barramento e grava em lote quando o buffer
/// chega a <see cref="BatchOptions.MaxSize"/> ou quando a leitura mais antiga passa de
/// <see cref="BatchOptions.FlushInterval"/>. Se o banco falhar, mantém as leituras e tenta de novo
/// com backoff, até o limite <see cref="BatchOptions.MaxPending"/> (acima dele, descarta as mais antigas).
/// </summary>
public sealed partial class BatchingReadingWriter(
    IReadingRepository repository,
    IReadingBus bus,
    TimeProvider time,
    IOptions<BatchOptions> options,
    ILogger<BatchingReadingWriter> logger)
{
    public const string ConsumerName = "persistence";

    private readonly BatchOptions _options = options.Value;
    private readonly List<Reading> _pending = [];
    private DateTimeOffset _oldestAt;
    private DateTimeOffset? _retryAt;
    private int _failures;
    private long _written;
    private long _dropped;

    public long Written => Interlocked.Read(ref _written);

    public long Dropped => Interlocked.Read(ref _dropped);

    public async Task RunAsync(CancellationToken ct)
    {
        var reader = bus.Subscribe(ConsumerName);
        try
        {
            while (true)
            {
                Drain(reader);
                var now = time.GetUtcNow();
                var retryReady = _retryAt is null || now >= _retryAt;
                if (retryReady && IsDue(now))
                {
                    await FlushAsync(ct);
                    continue;
                }

                if (!await WaitForDataAsync(reader, NextDeadline() - now, ct))
                {
                    break; // barramento encerrado
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // desligamento: cai no flush final abaixo
        }

        Drain(reader);
        if (_pending.Count > 0)
        {
            // Última tentativa ao desligar, para não perder o que está no buffer.
            await FlushAsync(CancellationToken.None);
        }
    }

    private bool IsDue(DateTimeOffset now) =>
        _pending.Count >= _options.MaxSize ||
        (_pending.Count > 0 && now - _oldestAt >= _options.FlushInterval);

    private DateTimeOffset? NextDeadline()
    {
        if (_pending.Count == 0)
        {
            return null;
        }

        var flushAt = _oldestAt + _options.FlushInterval;
        return _retryAt is { } retry && retry > flushAt ? retry : flushAt;
    }

    private void Drain(ChannelReader<Reading> reader)
    {
        var drained = 0;
        while ((_pending.Count < _options.MaxSize || _retryAt is not null) &&
               drained < _options.MaxPending &&
               reader.TryRead(out var reading))
        {
            if (_pending.Count == 0)
            {
                _oldestAt = time.GetUtcNow();
            }

            _pending.Add(reading);
            drained++;
        }

        var overflow = _pending.Count - _options.MaxPending;
        if (overflow > 0)
        {
            _pending.RemoveRange(0, overflow);
            Interlocked.Add(ref _dropped, overflow);
            LogDropped(overflow, _options.MaxPending);
        }
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        while (_pending.Count > 0)
        {
            var batch = _pending.GetRange(0, Math.Min(_options.MaxSize, _pending.Count));
            try
            {
                await repository.AddBatchAsync(batch, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // falha do banco não pode derrubar o consumidor
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _failures++;
                var delay = TimeSpan.FromMilliseconds(Math.Min(
                    _options.RetryDelay.TotalMilliseconds * Math.Pow(2, Math.Min(_failures - 1, 20)),
                    _options.MaxRetryDelay.TotalMilliseconds));
                _retryAt = time.GetUtcNow() + delay;
                LogFlushFailed(ex, batch.Count, _pending.Count, delay);
                return;
            }

            _pending.RemoveRange(0, batch.Count);
            Interlocked.Add(ref _written, batch.Count);
            _failures = 0;
            _retryAt = null;
        }
    }

    private async Task<bool> WaitForDataAsync(ChannelReader<Reading> reader, TimeSpan? timeout, CancellationToken ct)
    {
        if (timeout is null)
        {
            return await reader.WaitToReadAsync(ct);
        }

        if (timeout <= TimeSpan.Zero)
        {
            return true;
        }

        using var timeoutCts = new CancellationTokenSource(timeout.Value, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            return await reader.WaitToReadAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return true; // prazo de flush chegou
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao gravar lote de {BatchSize} leituras ({Pending} pendentes); nova tentativa em {Delay}")]
    private partial void LogFlushFailed(Exception ex, int batchSize, int pending, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Buffer de persistência cheio: {Count} leituras antigas descartadas (limite {Limit})")]
    private partial void LogDropped(int count, int limit);
}
