using System.Text.Json;
using System.Threading.Channels;
using CodeControl.Contracts;
using CodeControl.Core.Storage;
using CodeControl.Core.Values;
using CodeControl.Historian.External;
using CodeControl.Historian.Local;
using CodeControl.Runtime.Buffering;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.Logging;

namespace CodeControl.Historian.Recording;

/// <summary>
/// Transforma amostras em registros (seção 18) e os entrega aos destinos:
/// <list type="bullet">
/// <item>histórico local → history.db, em lotes;</item>
/// <item>bancos externos → buffer.db (store and forward); cada <see cref="ExternalForwarder"/> esvazia o seu destino.</item>
/// </list>
/// Recebe as amostras do motor por uma fila limitada: se a fila enche (disco muito lento), as amostras excedentes
/// são contadas em <see cref="DroppedSamples"/> e aparecem na tela — nunca há perda silenciosa.
/// </summary>
public sealed partial class HistoryRecorder : IAcquisitionSampleSink
{
    public const int QueueCapacity = 200_000;
    public const int FlushRecords = 2_000;
    public const int MaxPendingLocal = 200_000;
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(500);

    private readonly Channel<AcquiredSample> _samples = Channel.CreateBounded<AcquiredSample>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly HistoryDatabase _history;
    private readonly IOfflineBuffer _buffer;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Dictionary<Guid, (VariableValue Value, DataQuality Quality, DateTimeOffset At)> _last = [];
    private readonly Dictionary<Guid, (VariableValue Value, DateTimeOffset At)> _lastGood = [];
    private readonly Dictionary<Guid, bool> _triggerStates = [];
    private readonly List<HistoryRecord> _pendingLocal = [];
    private readonly Dictionary<string, List<BufferEntry>> _pendingExternal = [];
    private readonly Dictionary<Guid, List<TableRow>> _pendingLocalRows = [];
    private volatile RecorderPlan _plan = RecorderPlan.Empty;
    private volatile string? _blockedReason;
    private long _droppedSamples;
    private long _written;
    private long _rejected;
    private long _discardedByBuffer;
    private string? _lastError;
    private DateTimeOffset _lastFlush;

    public HistoryRecorder(HistoryDatabase history, IOfflineBuffer buffer, TimeProvider clock, ILogger<HistoryRecorder> logger)
    {
        _history = history;
        _buffer = buffer;
        _clock = clock;
        _logger = logger;
        _lastFlush = clock.GetUtcNow();
    }

    public long DroppedSamples => Interlocked.Read(ref _droppedSamples);

    public long RecordsWritten => Interlocked.Read(ref _written);

    public long RejectedRecords => Interlocked.Read(ref _rejected);

    public long DiscardedByBuffer => Interlocked.Read(ref _discardedByBuffer);

    public string? BlockedReason => _blockedReason;

    public string? LastError => Volatile.Read(ref _lastError);

    public RecorderPlan Plan => _plan;

    /// <summary>
    /// Últimos valores do motor (tabelas personalizadas por intervalo). Definido pelo módulo ao iniciar: o motor
    /// depende do gravador (destino de amostras), então o gravador não pode depender do motor no construtor.
    /// </summary>
    public Func<IReadOnlyList<VariableSnapshot>> Snapshots { get; set; } = () => [];

    /// <summary>Limite global com a política "interromper e alertar": o histórico local para de gravar até sair do limite.</summary>
    public void Block(string? reason) => _blockedReason = reason;

    public void Apply(RecorderPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _history.SyncVariables(plan.Meta.Values.Where(m => plan.Watched.Contains(m.Id)).ToList());
        var now = _clock.GetUtcNow();
        foreach (var table in plan.IntervalTables.Where(t => t.Runtime.NextDue == default))
        {
            table.Runtime.NextDue = Align(now, table.Table.IntervalMs).AddMilliseconds(table.Table.IntervalMs);
        }

        _plan = plan;
    }

    public void OnSample(in AcquiredSample sample)
    {
        if (!_plan.Watched.Contains(sample.VariableId))
        {
            return;
        }

        if (!_samples.Writer.TryWrite(sample))
        {
            Interlocked.Increment(ref _droppedSamples);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var reader = _samples.Reader;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var plan = _plan;
                var processed = 0;
                while (processed < 10_000 && reader.TryRead(out var sample))
                {
                    Process(plan, sample);
                    processed++;
                }

                var now = _clock.GetUtcNow();
                TickTables(plan, now);
                if (now - _lastFlush >= FlushInterval || _pendingLocal.Count >= FlushRecords || PendingExternal() >= FlushRecords)
                {
                    Flush(plan);
                    _lastFlush = now;
                }

                if (processed == 0)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    wait.CancelAfter(TimeSpan.FromMilliseconds(100));
                    try
                    {
                        await reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        // Encerramento: grava o que já virou registro.
        while (reader.TryRead(out var sample))
        {
            Process(_plan, sample);
        }

        Flush(_plan);
    }

    internal void Process(RecorderPlan plan, AcquiredSample sample)
    {
        _last[sample.VariableId] = (sample.Value, sample.Quality, sample.Timestamp);
        if (sample.Quality == DataQuality.Good && sample.Value.HasValue)
        {
            _lastGood[sample.VariableId] = (sample.Value, sample.Timestamp);
        }

        if (plan.Variables.TryGetValue(sample.VariableId, out var vp) &&
            StoragePolicyEvaluator.ShouldStore(vp.Settings, vp.Variable.StorageIntervalMs, vp.Variable.Deadband, vp.State, sample.Value, sample.Quality, sample.Timestamp))
        {
            AddRecord(plan, vp, sample.Value, sample.Quality, sample.Timestamp);
        }

        var dependents = plan.TriggerDependents.GetValueOrDefault(sample.VariableId);
        var tables = plan.TriggerTables.GetValueOrDefault(sample.VariableId);
        if ((dependents is null && tables is null) || sample.Quality != DataQuality.Good || StoragePolicyEvaluator.AsTriggerState(sample.Value) is not { } current)
        {
            return;
        }

        bool? previous = _triggerStates.TryGetValue(sample.VariableId, out var p) ? p : null;
        _triggerStates[sample.VariableId] = current;
        foreach (var dependent in dependents ?? [])
        {
            if (StoragePolicyEvaluator.IsTriggered(dependent.Settings.TriggerEdge, previous, current) &&
                _last.TryGetValue(dependent.Variable.Id, out var last) && last.Quality is not (DataQuality.Waiting or DataQuality.Disabled))
            {
                AddRecord(plan, dependent, last.Value, last.Quality, sample.Timestamp);
            }
        }

        foreach (var table in tables ?? [])
        {
            if (StoragePolicyEvaluator.IsTriggered(table.Table.TriggerEdge, previous, current))
            {
                AddRow(table, BuildRow(table, sample.Timestamp, sample.Timestamp));
            }
        }
    }

    internal void Flush(RecorderPlan plan)
    {
        FlushLocal(plan);
        FlushLocalRows(plan);
        foreach (var (destination, entries) in _pendingExternal)
        {
            if (entries.Count == 0)
            {
                continue;
            }

            var database = plan.Destinations.Values.FirstOrDefault(d => StorageDestinations.Key(d.Id) == destination);
            if (database is null)
            {
                entries.Clear();
                continue;
            }

            try
            {
                var result = _buffer.Enqueue(destination, entries, new BufferLimits(database.BufferMaxRecords, database.BufferFullPolicy == BufferFullPolicy.DiscardOldest));
                if (result.Discarded > 0)
                {
                    Interlocked.Add(ref _discardedByBuffer, result.Discarded);
                    LogBufferDiscarded(_logger, database.Name, result.Discarded, database.BufferMaxRecords);
                }

                entries.Clear();
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                SetError($"Falha ao gravar no buffer offline ({database.Name}): {ex.Message}");
                LogBufferFailed(_logger, ex, database.Name);
                TrimPending(entries, database.Name);
            }
        }
    }

    private void FlushLocal(RecorderPlan plan)
    {
        if (_pendingLocal.Count == 0)
        {
            return;
        }

        if (_blockedReason is not null)
        {
            Interlocked.Add(ref _rejected, _pendingLocal.Count);
            _pendingLocal.Clear();
            return;
        }

        try
        {
            var (written, skipped) = _history.Insert(_pendingLocal, plan.TypeOf);
            Interlocked.Add(ref _written, written);
            if (skipped > 0)
            {
                Interlocked.Add(ref _rejected, skipped);
            }

            _pendingLocal.Clear();
            Volatile.Write(ref _lastError, null);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            // Ex.: disco cheio. Os registros ficam na memória para a próxima tentativa, até o limite.
            SetError($"Falha ao gravar o histórico local: {ex.Message}");
            LogLocalFailed(_logger, ex, _pendingLocal.Count);
            if (_pendingLocal.Count > MaxPendingLocal)
            {
                var excess = _pendingLocal.Count - MaxPendingLocal;
                _pendingLocal.RemoveRange(0, excess);
                Interlocked.Add(ref _rejected, excess);
            }
        }
    }

    private void FlushLocalRows(RecorderPlan plan)
    {
        foreach (var (tableId, rows) in _pendingLocalRows)
        {
            if (rows.Count == 0)
            {
                continue;
            }

            var table = plan.AllTables.FirstOrDefault(t => t.Table.Id == tableId);
            if (table is null)
            {
                rows.Clear();
                continue;
            }

            try
            {
                _history.WriteGate.Wait();
                try
                {
                    using var connection = _history.Open();
                    using var transaction = connection.BeginTransaction();
                    TableWriter.WriteRowsAsync(connection, transaction, SqliteDialect.Instance, null, table.Spec,
                        rows.Select(r => (r.RecordId, r.Timestamp, (Func<string, object?>)(c => r.Values.GetValueOrDefault(c)))).ToList(),
                        CancellationToken.None).GetAwaiter().GetResult();
                    transaction.Commit();
                }
                finally
                {
                    _history.WriteGate.Release();
                }

                table.Runtime.LastError = null;
                rows.Clear();
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                table.Runtime.LastError = ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase)
                    ? $"A tabela '{table.Table.TableName}' não existe no histórico local: use 'Verificar estrutura' e crie a tabela."
                    : ex.Message;
                LogTableFailed(_logger, ex, table.Table.Name, rows.Count);
                Interlocked.Add(ref _rejected, rows.Count);
                rows.Clear();
            }
        }
    }

    private void TickTables(RecorderPlan plan, DateTimeOffset now)
    {
        foreach (var table in plan.IntervalTables)
        {
            if (now < table.Runtime.NextDue)
            {
                continue;
            }

            var slot = Align(now, table.Table.IntervalMs);
            AddRow(table, BuildRow(table, slot, now));
            table.Runtime.NextDue = slot.AddMilliseconds(table.Table.IntervalMs);
        }
    }

    /// <summary>
    /// Monta uma linha do modelo B no instante <paramref name="slot"/>. Nada é inventado: sem leitura válida
    /// dentro da idade máxima, a coluna fica nula e a qualidade diz o porquê.
    /// </summary>
    internal TableRow BuildRow(TablePlan table, DateTimeOffset slot, DateTimeOffset now)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var snapshots = Snapshots().ToDictionary(s => s.VariableId);
        foreach (var (column, (variableId, kind)) in table.Columns)
        {
            object? value = null;
            string quality;
            var snapshot = snapshots.GetValueOrDefault(variableId);
            var maxAge = TimeSpan.FromMilliseconds(table.Table.MaxAgeMs);
            if (snapshot is { Quality: DataQuality.Good, Timestamp: { } at } && snapshot.Value.HasValue && now - at <= maxAge)
            {
                value = TableRow.ValueOf(snapshot.Value, kind);
                quality = QualityText.Of(DataQuality.Good);
            }
            else if (table.Table.MissingValuePolicy == MissingValuePolicy.LastValid && _lastGood.TryGetValue(variableId, out var good) && now - good.At <= maxAge)
            {
                value = TableRow.ValueOf(good.Value, kind);
                quality = QualityText.LastValid;
            }
            else
            {
                quality = snapshot is null ? QualityText.Missing : snapshot.Quality == DataQuality.Good ? QualityText.Missing : QualityText.Of(snapshot.Quality);
            }

            values[column] = value;
            if (table.Table.IncludeQualityColumns)
            {
                values[column + StorageTable.QualitySuffix] = quality;
            }
        }

        return new TableRow(Guid.CreateVersion7(), slot, values);
    }

    private void AddRow(TablePlan table, TableRow row)
    {
        table.Runtime.Rows++;
        table.Runtime.LastRow = row.Timestamp;
        if (table.DestinationKey is { } destination)
        {
            Pending(destination).Add(new BufferEntry(StorageDestinations.TableTarget(table.Table.Id), row.RecordId, row.Timestamp,
                JsonSerializer.Serialize(row.ToPayload(), PayloadJson.Options)));
            return;
        }

        if (!_pendingLocalRows.TryGetValue(table.Table.Id, out var rows))
        {
            rows = [];
            _pendingLocalRows[table.Table.Id] = rows;
        }

        rows.Add(row);
    }

    private void AddRecord(RecorderPlan plan, VariablePlan vp, VariableValue value, DataQuality quality, DateTimeOffset at)
    {
        vp.State.Remember(value, quality, at);
        var record = new HistoryRecord(Guid.CreateVersion7(), vp.Variable.Id, at, value, quality);
        if (vp.Targets.Local)
        {
            _pendingLocal.Add(record);
        }

        foreach (var databaseId in vp.Targets.External)
        {
            if (!plan.Destinations.ContainsKey(databaseId))
            {
                continue; // banco desabilitado: a variável continua no histórico local e nos demais destinos
            }

            var payload = HistoryPayload.From(record, vp.Variable.DataType);
            Pending(StorageDestinations.Key(databaseId)).Add(new BufferEntry(StorageDestinations.HistoryTarget, record.RecordId, at, JsonSerializer.Serialize(payload, PayloadJson.Options)));
        }
    }

    private List<BufferEntry> Pending(string destination)
    {
        if (!_pendingExternal.TryGetValue(destination, out var list))
        {
            list = [];
            _pendingExternal[destination] = list;
        }

        return list;
    }

    private int PendingExternal() => _pendingExternal.Values.Sum(l => l.Count);

    private void TrimPending(List<BufferEntry> entries, string name)
    {
        if (entries.Count <= MaxPendingLocal)
        {
            return;
        }

        var excess = entries.Count - MaxPendingLocal;
        entries.RemoveRange(0, excess);
        Interlocked.Add(ref _discardedByBuffer, excess);
        LogBufferDiscarded(_logger, name, excess, MaxPendingLocal);
    }

    private void SetError(string message) => Volatile.Write(ref _lastError, message);

    private static DateTimeOffset Align(DateTimeOffset now, int intervalMs)
    {
        var ms = now.ToUnixTimeMilliseconds();
        return DateTimeOffset.FromUnixTimeMilliseconds(ms - (ms % intervalMs));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Buffer offline de '{Name}' cheio: {Count} registro(s) descartado(s) (capacidade {Capacity}).")]
    private static partial void LogBufferDiscarded(ILogger logger, string name, long count, long capacity);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao gravar no buffer offline de '{Name}'.")]
    private static partial void LogBufferFailed(ILogger logger, Exception exception, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao gravar {Count} registro(s) no histórico local; nova tentativa no próximo lote.")]
    private static partial void LogLocalFailed(ILogger logger, Exception exception, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Tabela personalizada '{Name}': falha ao gravar {Count} linha(s) no histórico local.")]
    private static partial void LogTableFailed(ILogger logger, Exception exception, string name, int count);
}
