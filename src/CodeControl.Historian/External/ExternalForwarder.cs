using System.Data.Common;
using System.Text.Json;
using CodeControl.Contracts;
using CodeControl.Core.Storage;
using CodeControl.Historian.Local;
using CodeControl.Historian.Recording;
using CodeControl.Runtime.Buffering;
using Microsoft.Extensions.Logging;

namespace CodeControl.Historian.External;

/// <summary>
/// Esvazia o buffer de um banco externo (store and forward, seção 19). Um por destino: a falha de um banco
/// não afeta os outros nem a aquisição.
/// <list type="number">
/// <item>Lê um lote do buffer (por alvo: histórico ou tabela), na ordem de chegada.</item>
/// <item>Grava numa transação, com INSERT idempotente pelo RecordId (reenvio não duplica).</item>
/// <item>Só depois do COMMIT remove o lote do buffer.</item>
/// </list>
/// Sem banco: guarda o erro, espera com recuo progressivo e tenta de novo. Depois da volta, esvazia na velocidade
/// de recuperação configurada.
/// </summary>
public sealed partial class ExternalForwarder : IAsyncDisposable
{
    private readonly DatabaseConnectionFactory _connections;
    private readonly IOfflineBuffer _buffer;
    private readonly Func<RecorderPlan> _plan;
    private readonly Func<Guid, VariableMeta?> _meta;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<Guid> _syncedVariables = [];
    private readonly string _destination;
    private Task? _loop;
    private DbConnection? _connection;
    private volatile ExternalDatabase _database;
    private long _sent;
    private int _failures;

    public ExternalForwarder(ExternalDatabase database, DatabaseConnectionFactory connections, IOfflineBuffer buffer, Func<RecorderPlan> plan, Func<Guid, VariableMeta?> meta, TimeProvider clock, ILogger logger)
    {
        _database = database;
        _connections = connections;
        _buffer = buffer;
        _plan = plan;
        _meta = meta;
        _clock = clock;
        _logger = logger;
        _destination = StorageDestinations.Key(database.Id);
    }

    public Guid DatabaseId => _database.Id;

    public bool Available { get; private set; }

    public DateTimeOffset? LastSync { get; private set; }

    public DateTimeOffset? UnavailableSince { get; private set; }

    public string? LastError { get; private set; }

    public bool Recovering { get; private set; }

    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Atualiza o cadastro sem perder o estado (as alterações valem no próximo ciclo).</summary>
    public void Update(ExternalDatabase database)
    {
        var previous = _database;
        _database = database;
        if (previous.Host != database.Host || previous.Port != database.Port || previous.Database != database.Database ||
            previous.UserName != database.UserName || previous.ProtectedPassword != database.ProtectedPassword || previous.Kind != database.Kind ||
            previous.UseTls != database.UseTls || previous.TrustServerCertificate != database.TrustServerCertificate ||
            previous.IntegratedSecurity != database.IntegratedSecurity || previous.Schema != database.Schema)
        {
            Interlocked.Exchange(ref _failures, 0);
            _syncedVariables.Clear();
            _wake.Release();
        }
    }

    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Start() => _loop = Task.Run(() => RunAsync(_stop.Token));

    public DestinationStatus GetStatus()
    {
        var d = _database;
        return new DestinationStatus(d.Id, d.Name, d.Kind.DisplayName(), d.Endpoint, d.Enabled, Available, _buffer.Count(_destination),
            d.BufferMaxRecords, 0, Sent, _buffer.Discarded(_destination), LastSync, UnavailableSince, Recovering, LastError);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await CloseAsync().ConfigureAwait(false);
        _stop.Dispose();
        _wake.Dispose();
    }

    /// <summary>Um ciclo: expira o que passou da retenção e envia lotes até esvaziar ou falhar. Público para testes.</summary>
    public async Task<int> CycleAsync(CancellationToken ct)
    {
        var database = _database;
        var expired = _buffer.Expire(_destination, _clock.GetUtcNow().AddHours(-database.BufferRetentionHours));
        if (expired > 0)
        {
            LogExpired(_logger, database.Name, expired, database.BufferRetentionHours);
        }

        var pendingBefore = _buffer.Count(_destination);
        if (pendingBefore == 0)
        {
            Recovering = false;
            return 0;
        }

        var connection = await EnsureConnectionAsync(database, ct).ConfigureAwait(false);
        var total = 0;
        var dialect = SqlDialects.For(database.Kind);
        var schema = database.EffectiveSchema;
        foreach (var target in _buffer.TargetKeys(_destination))
        {
            while (!ct.IsCancellationRequested)
            {
                var batch = _buffer.Peek(_destination, database.BatchSize, target);
                if (batch.Count == 0)
                {
                    break;
                }

                await using (var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
                {
                    await WriteAsync(connection, transaction, dialect, schema, database, target, batch, ct).ConfigureAwait(false);
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                }

                _buffer.Remove(_destination, batch.Select(b => b.Sequence).ToList());
                total += batch.Count;
                Interlocked.Add(ref _sent, batch.Count);
                LastSync = _clock.GetUtcNow();

                // Recuperação: depois de uma queda, envia na velocidade configurada para não sobrecarregar o banco.
                Recovering = _buffer.Count(_destination) > database.BatchSize;
                if (Recovering)
                {
                    var delay = TimeSpan.FromSeconds((double)batch.Count / database.RecoveryRecordsPerSecond);
                    await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
                }

                if (batch.Count < database.BatchSize)
                {
                    break;
                }
            }
        }

        return total;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var database = _database;
            TimeSpan wait;
            try
            {
                await CycleAsync(ct).ConfigureAwait(false);
                if (UnavailableSince is not null)
                {
                    LogRecovered(_logger, database.Name);
                }

                Available = true;
                UnavailableSince = null;
                LastError = null;
                Interlocked.Exchange(ref _failures, 0);
                wait = TimeSpan.FromMilliseconds(database.WriteIntervalMs);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or TimeoutException or System.Security.Cryptography.CryptographicException or JsonException or OperationCanceledException)
            {
                var first = Available || LastError is null;
                Available = false;
                UnavailableSince ??= _clock.GetUtcNow();
                LastError = Describe(ex);
                Recovering = false;
                await CloseAsync().ConfigureAwait(false);
                if (first)
                {
                    LogUnavailable(_logger, database.Name, LastError);
                }

                var failures = Interlocked.Increment(ref _failures);
                wait = database.AutoReconnect
                    ? TimeSpan.FromMilliseconds(Math.Min(60_000, database.WriteIntervalMs * Math.Pow(2, Math.Min(failures, 6))))
                    : TimeSpan.FromMinutes(5);
            }

            try
            {
                await _wake.WaitAsync(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task WriteAsync(DbConnection connection, DbTransaction transaction, SqlDialect dialect, string? schema, ExternalDatabase database, string target, IReadOnlyList<BufferedItem> batch, CancellationToken ct)
    {
        if (target == StorageDestinations.HistoryTarget)
        {
            var records = batch.Select(b => (b.RecordId, JsonSerializer.Deserialize<HistoryPayload>(b.Payload, PayloadJson.Options)!)).ToList();
            var missing = records.Select(r => r.Item2.VariableId).Distinct().Where(id => !_syncedVariables.Contains(id)).ToList();
            var metas = missing.Select(id => _meta(id) ?? new VariableMeta(id, Guid.Empty, "?", id.ToString("D"), null, Core.Variables.DataType.Float64, null)).ToList();
            await TableWriter.UpsertVariablesAsync(connection, transaction, dialect, schema, TableSpecs.Variables(database.VariablesTable), metas, _clock.GetUtcNow(), ct).ConfigureAwait(false);
            await TableWriter.WriteHistoryAsync(connection, transaction, dialect, schema, TableSpecs.History(database.HistoryTable), records, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                _syncedVariables.Add(id);
            }

            return;
        }

        var tableId = Guid.Parse(target["table:".Length..]);
        var table = _plan().AllTables.FirstOrDefault(t => t.Table.Id == tableId)
                    ?? throw new InvalidOperationException($"Há {batch.Count} linha(s) pendente(s) de uma tabela personalizada desabilitada ou excluída; habilite-a de novo para enviar.");
        var spec = table.Spec;
        var kinds = spec.Columns.ToDictionary(c => c.Name, c => c.Kind, StringComparer.OrdinalIgnoreCase);
        var rows = batch.Select(b =>
        {
            var payload = JsonSerializer.Deserialize<RowPayload>(b.Payload, PayloadJson.Options)!;
            return (b.RecordId, payload.Timestamp, (Func<string, object?>)(column =>
                payload.Columns.TryGetValue(column, out var element) && kinds.TryGetValue(column, out var kind) ? TableWriter.FromJson(element, kind) : null));
        }).ToList();
        await TableWriter.WriteRowsAsync(connection, transaction, dialect, schema, spec, rows, ct).ConfigureAwait(false);
    }

    private async Task<DbConnection> EnsureConnectionAsync(ExternalDatabase database, CancellationToken ct)
    {
        if (_connection is { State: System.Data.ConnectionState.Open } open)
        {
            return open;
        }

        await CloseAsync().ConfigureAwait(false);
        var connection = _connections.Create(database);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _connection = connection;
        return connection;
    }

    private async Task CloseAsync()
    {
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static string Describe(Exception ex) => ex switch
    {
        OperationCanceledException or TimeoutException => "Sem resposta do banco dentro do timeout.",
        System.Security.Cryptography.CryptographicException => "A senha salva não pode ser aberta neste computador. Edite a conexão e informe a senha de novo.",
        _ => ex.Message,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Banco externo '{Name}' indisponível: {Reason}. Os registros ficam no buffer offline.")]
    private static partial void LogUnavailable(ILogger logger, string name, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Banco externo '{Name}' disponível: enviando o buffer offline.")]
    private static partial void LogRecovered(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Buffer de '{Name}': {Count} registro(s) passaram da retenção de {Hours} h e foram descartados.")]
    private static partial void LogExpired(ILogger logger, string name, long count, int hours);
}
