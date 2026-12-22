using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Storage;
using CodeControl.Core.Variables;
using CodeControl.Historian.External;
using CodeControl.Historian.Local;
using CodeControl.Historian.Recording;
using CodeControl.Runtime.Engine;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodeControl.Historian;

public sealed class HistorianOptions
{
    /// <summary>Pasta padrão do history.db (sobrescrita por <see cref="StorageLimits.Directory"/>).</summary>
    public required string HistoryDirectory { get; init; }

    public required string BufferDirectory { get; init; }

    public TimeSpan RetentionInterval { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Módulo de armazenamento do motor: liga gravador, limpeza e envio aos bancos externos ao ciclo de vida do host
/// e atende a interface por <see cref="IStorageRuntime"/>. Recarrega quando o cadastro muda.
/// </summary>
public sealed partial class StorageRuntimeService : IStorageRuntime, IHostedService, IAsyncDisposable
{
    public const int MaxPreviewRows = 200;

    private readonly HistoryDatabase _history;
    private readonly BufferDatabase _buffer;
    private readonly HistoryRecorder _recorder;
    private readonly RetentionService _retention;
    private readonly DatabaseConnectionFactory _connections;
    private readonly IExternalDatabaseRepository _databases;
    private readonly IStorageTableRepository _tables;
    private readonly IDeviceRepository _devices;
    private readonly IVariableRepository _variables;
    private readonly ISettingsRepository _settings;
    private readonly ISchemaChangeRepository _schemaChanges;
    private readonly AcquisitionEngine _engine;
    private readonly HistorianOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly Dictionary<Guid, ExternalForwarder> _forwarders = [];
    private CancellationTokenSource? _stop;
    private Task? _recorderLoop;
    private Task? _retentionLoop;
    private (DateTimeOffset At, long Written, double Rate) _rate;
    private int _disposed;

    public StorageRuntimeService(
        HistoryDatabase history,
        BufferDatabase buffer,
        HistoryRecorder recorder,
        RetentionService retention,
        DatabaseConnectionFactory connections,
        IExternalDatabaseRepository databases,
        IStorageTableRepository tables,
        IDeviceRepository devices,
        IVariableRepository variables,
        ISettingsRepository settings,
        ISchemaChangeRepository schemaChanges,
        AcquisitionEngine engine,
        HistorianOptions options,
        TimeProvider clock,
        ILoggerFactory loggerFactory)
    {
        _history = history;
        _buffer = buffer;
        _recorder = recorder;
        _retention = retention;
        _connections = connections;
        _databases = databases;
        _tables = tables;
        _devices = devices;
        _variables = variables;
        _settings = settings;
        _schemaChanges = schemaChanges;
        _engine = engine;
        _options = options;
        _clock = clock;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<StorageRuntimeService>();
        _rate = (clock.GetUtcNow(), 0, 0);
        _recorder.Snapshots = engine.GetVariableSnapshots;
    }

    public HistoryDatabase History => _history;

    public BufferDatabase Buffer => _buffer;

    public HistoryRecorder Recorder => _recorder;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _history.Initialize();
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
        _engine.ConfigurationReloaded += OnConfigurationReloaded;
        var token = _stop.Token;
        _recorderLoop = Task.Run(() => _recorder.RunAsync(token), CancellationToken.None);
        _retentionLoop = Task.Run(() => RetentionLoopAsync(token), CancellationToken.None);
        LogStarted(_logger, _history.DatabasePath, _buffer.DatabasePath);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.ConfigurationReloaded -= OnConfigurationReloaded;
        if (_stop is not null)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        foreach (var task in new[] { _recorderLoop, _retentionLoop })
        {
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }

        List<ExternalForwarder> forwarders;
        lock (_forwarders)
        {
            forwarders = [.. _forwarders.Values];
            _forwarders.Clear();
        }

        foreach (var forwarder in forwarders)
        {
            await forwarder.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stop?.Dispose();
        _reloadGate.Dispose();
        _retention.Dispose();
    }

    /// <summary>Relê o cadastro e ajusta gravador e destinos.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var devices = await _devices.ListAsync(ct).ConfigureAwait(false);
            var variables = await _variables.ListAsync(ct).ConfigureAwait(false);
            var tables = await _tables.ListAsync(ct).ConfigureAwait(false);
            var databases = await _databases.ListAsync(ct).ConfigureAwait(false);
            var plan = RecorderPlan.Build(devices, variables, tables, databases, _recorder.Plan);
            _recorder.Apply(plan);

            var stale = new List<ExternalForwarder>();
            lock (_forwarders)
            {
                foreach (var id in _forwarders.Keys.Where(id => !plan.Destinations.ContainsKey(id)).ToList())
                {
                    stale.Add(_forwarders[id]);
                    _forwarders.Remove(id);
                }

                foreach (var database in plan.Destinations.Values)
                {
                    if (_forwarders.TryGetValue(database.Id, out var existing))
                    {
                        existing.Update(database);
                        continue;
                    }

                    var forwarder = new ExternalForwarder(database, _connections, _buffer, () => _recorder.Plan, MetaOf, _clock, _loggerFactory.CreateLogger<ExternalForwarder>());
                    _forwarders[database.Id] = forwarder;
                    forwarder.Start();
                }
            }

            foreach (var forwarder in stale)
            {
                await forwarder.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    public async Task<StorageStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var databases = await _databases.ListAsync(ct).ConfigureAwait(false);
        var tables = await _tables.ListAsync(ct).ConfigureAwait(false);
        var stats = _history.FileStats();
        var (oldest, newest) = _history.Range();
        var written = _recorder.RecordsWritten;
        var now = _clock.GetUtcNow();
        var elapsed = (now - _rate.At).TotalSeconds;
        if (elapsed >= 1)
        {
            _rate = (now, written, (written - _rate.Written) / elapsed);
        }

        var records = _retention.EstimatedRecords(written);
        var local = new LocalHistoryStatus(
            _history.DatabasePath, stats.FileBytes, stats.UsedBytes, stats.WalBytes, stats.FreePagesPercent,
            records < 0 ? _history.CountRecords() : records, oldest, newest, RetentionService.FreeDiskBytes(_history.DatabasePath) ?? -1,
            written, _rate.Rate, _recorder.DroppedSamples, _recorder.RejectedRecords, _recorder.BlockedReason,
            _retention.LastCleanup, _retention.DeletedTotal, _retention.ArchivedTotal, _retention.LastCompaction,
            _recorder.LastError ?? _retention.LastError);

        Dictionary<Guid, DestinationStatus> live;
        lock (_forwarders)
        {
            live = _forwarders.Values.ToDictionary(f => f.DatabaseId, f => f.GetStatus());
        }

        var bufferBytes = _buffer.FileBytes();
        var destinations = databases.Select(d => live.TryGetValue(d.Id, out var s)
                ? s with { BufferBytes = bufferBytes }
                : new DestinationStatus(d.Id, d.Name, d.Kind.DisplayName(), d.Endpoint, d.Enabled, false, _buffer.Count(StorageDestinations.Key(d.Id)),
                    d.BufferMaxRecords, bufferBytes, 0, _buffer.Discarded(StorageDestinations.Key(d.Id)), null, null, false,
                    d.Enabled ? "Aguardando recarga do cadastro." : "Desabilitado: nada é enviado nem acumulado para este banco."))
            .ToList();

        var plan = _recorder.Plan;
        var names = databases.ToDictionary(d => d.Id, d => d.Name);
        var tableStatuses = tables.Select(t =>
        {
            var active = plan.AllTables.FirstOrDefault(p => p.Table.Id == t.Id);
            var destination = t.DestinationId is { } id ? names.GetValueOrDefault(id, "(banco excluído)") : "Histórico local";
            var error = active?.Runtime.LastError
                        ?? (!t.Enabled ? "Desabilitada." : active is null ? "Parada: o banco de destino está desabilitado." : null);
            return new StorageTableStatus(t.Id, t.Name, destination, t.Enabled, active?.Runtime.Rows ?? 0, active?.Runtime.LastRow, error);
        }).ToList();

        var alerts = _retention.Alerts.ToList();
        foreach (var d in destinations.Where(d => d.Enabled && d.BufferCapacity > 0))
        {
            var database = databases.First(x => x.Id == d.DatabaseId);
            if (d.Pending * 100 >= d.BufferCapacity * database.CapacityAlertPercent)
            {
                alerts.Add(new StorageAlert(now, "Alerta", $"Buffer de '{d.Name}' com {d.Pending * 100 / d.BufferCapacity} % da capacidade ({d.Pending:N0} de {d.BufferCapacity:N0})."));
            }
        }

        if (_recorder.DroppedSamples > 0)
        {
            alerts.Add(new StorageAlert(now, "Alerta", $"{_recorder.DroppedSamples:N0} amostra(s) não chegaram ao gravador (fila cheia)."));
        }

        return new StorageStatus(_stop is { IsCancellationRequested: false }, local, destinations, tableStatuses, alerts);
    }

    public async Task<StorageOperationResult> TestDatabaseAsync(Guid databaseId, CancellationToken ct = default)
    {
        var database = await _databases.GetAsync(databaseId, ct).ConfigureAwait(false);
        if (database is null)
        {
            return new StorageOperationResult(false, "Conexão não encontrada.");
        }

        return await TestAsync(database, ct).ConfigureAwait(false);
    }

    public Task<StorageOperationResult> TestDatabaseSettingsAsync(ExternalDatabase draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var problems = draft.Validate().Select(e => e.Message).ToList();
        return problems.Count > 0
            ? Task.FromResult(new StorageOperationResult(false, "Corrija antes de testar: " + string.Join(" ", problems)))
            : TestAsync(draft, ct);
    }

    private async Task<StorageOperationResult> TestAsync(ExternalDatabase database, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await using var connection = _connections.Create(database);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: ct)).ConfigureAwait(false);
            return new StorageOperationResult(true, $"Conectado a {database.Kind.DisplayName()} {connection.ServerVersion} em {watch.ElapsedMilliseconds} ms.");
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return new StorageOperationResult(false, $"Falha ao conectar: {ExternalForwarder.Describe(ex)}");
        }
    }

    public async Task<StructurePlan> InspectStructureAsync(Guid? databaseId, CancellationToken ct = default)
    {
        try
        {
            var (target, dialect, schema, specs, open) = await StructureTargetAsync(databaseId, ct).ConfigureAwait(false);
            await using var connection = await open().ConfigureAwait(false);
            return await SchemaPlanner.PlanAsync(connection, dialect, schema, target, specs, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            return new StructurePlan(databaseId is null ? "Histórico local" : "Banco externo", [], string.Empty, $"Não foi possível ler a estrutura: {ExternalForwarder.Describe(ex)}");
        }
    }

    public async Task<StorageOperationResult> ApplyStructureAsync(Guid? databaseId, string fingerprint, string user, CancellationToken ct = default)
    {
        try
        {
            var (target, dialect, schema, specs, open) = await StructureTargetAsync(databaseId, ct).ConfigureAwait(false);
            await using var connection = await open().ConfigureAwait(false);
            var plan = await SchemaPlanner.PlanAsync(connection, dialect, schema, target, specs, ct).ConfigureAwait(false);
            if (!string.Equals(plan.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return new StorageOperationResult(false, "A estrutura mudou desde a prévia. Verifique de novo antes de aplicar.");
            }

            if (!plan.HasChanges)
            {
                return new StorageOperationResult(true, "Nada a alterar: a estrutura já está completa.");
            }

            foreach (var item in plan.Items.Where(i => i.Statements.Count > 0))
            {
                foreach (var statement in item.Statements)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = statement;
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await _schemaChanges.AddAsync(new SchemaChange(_clock.GetUtcNow(), target, item.Table, string.Join(";\n", item.Statements), user), ct).ConfigureAwait(false);
            }

            var count = plan.Statements.Count();
            LogStructureApplied(_logger, target, count, user);
            return new StorageOperationResult(true, $"Estrutura aplicada em {target}: {count} comando(s).");
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            return new StorageOperationResult(false, $"Falha ao aplicar a estrutura: {ExternalForwarder.Describe(ex)}");
        }
    }

    public async Task<IReadOnlyList<string>> ListTablesAsync(Guid? databaseId, CancellationToken ct = default)
    {
        var (_, dialect, schema, _, open) = await StructureTargetAsync(databaseId, ct).ConfigureAwait(false);
        await using var connection = await open().ConfigureAwait(false);
        var tables = await dialect.ListTablesAsync(connection, schema, ct).ConfigureAwait(false);
        return databaseId is null ? [.. tables.Where(t => t is not "Meta"), "HistoryView"] : tables;
    }

    public async Task<TablePreview> PreviewTableAsync(Guid? databaseId, string table, int maxRows, CancellationToken ct = default)
    {
        maxRows = Math.Clamp(maxRows, 1, MaxPreviewRows);
        try
        {
            var (_, dialect, schema, _, open) = await StructureTargetAsync(databaseId, ct).ConfigureAwait(false);
            await using var connection = await open().ConfigureAwait(false);
            var known = await dialect.ListTablesAsync(connection, schema, ct).ConfigureAwait(false);
            var name = known.FirstOrDefault(t => string.Equals(t, table, StringComparison.OrdinalIgnoreCase))
                       ?? (databaseId is null && string.Equals(table, "HistoryView", StringComparison.OrdinalIgnoreCase) ? "HistoryView" : null);
            if (name is null)
            {
                return new TablePreview(table, [], [], null, $"A tabela '{table}' não existe neste banco.");
            }

            var columns = await dialect.ReadColumnsAsync(connection, schema, [name], ct).ConfigureAwait(false);
            var columnNames = columns.GetValueOrDefault(name)?.Keys ?? Enumerable.Empty<string>();
            var orderBy = new[] { "TimestampUTC", StorageTable.TimestampColumn, "RecordId" }
                .FirstOrDefault(c => columnNames.Contains(c, StringComparer.OrdinalIgnoreCase));
            await using var command = connection.CreateCommand();
            command.CommandText = dialect.SelectLatest(schema, name, maxRows, orderBy);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var header = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<IReadOnlyList<string?>>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => Format(reader.IsDBNull(i) ? null : reader.GetValue(i))).ToList());
            }

            await reader.CloseAsync().ConfigureAwait(false);
            long? total = null;
            await using (var count = connection.CreateCommand())
            {
                count.CommandText = $"SELECT COUNT(*) FROM {dialect.Qualify(schema, name)}";
                total = Convert.ToInt64(await count.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }

            return new TablePreview(name, header, rows, total, null);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            return new TablePreview(table, [], [], null, $"Falha ao ler a tabela: {ExternalForwarder.Describe(ex)}");
        }
    }

    public async Task<StorageOperationResult> RunCleanupAsync(string user, CancellationToken ct = default)
    {
        var limits = await LimitsAsync(ct).ConfigureAwait(false);
        var removed = await _retention.RunCycleAsync(limits, ArchiveDirectory(), ct).ConfigureAwait(false);
        LogManualCleanup(_logger, user, removed);
        return _retention.LastError is { } error
            ? new StorageOperationResult(false, $"A limpeza falhou: {error}")
            : new StorageOperationResult(true, removed == 0 ? "Limpeza concluída: nenhum registro fora dos limites." : $"Limpeza concluída: {removed:N0} registro(s) removido(s).");
    }

    public async Task<StorageOperationResult> CompactAsync(string user, CancellationToken ct = default)
    {
        var before = _history.FileStats().FileBytes;
        try
        {
            await _retention.CompactAsync(ct).ConfigureAwait(false);
            _buffer.IncrementalVacuum();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            return new StorageOperationResult(false, $"A compactação falhou: {ex.Message}");
        }

        var after = _history.FileStats().FileBytes;
        LogManualCompaction(_logger, user, before / 1024, after / 1024);
        return new StorageOperationResult(true, $"Histórico compactado: {before / 1024:N0} KB → {after / 1024:N0} KB.");
    }

    public async Task<HistoryResult> QueryHistoryAsync(HistoryQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            var variables = (await _variables.ListAsync(ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
            var devices = (await _devices.ListAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id, d => d.Name);
            HistoryVariableInfo? Info(Guid id)
            {
                if (variables.TryGetValue(id, out var v))
                {
                    return new HistoryVariableInfo(id, v.Name, devices.GetValueOrDefault(v.DeviceId, "?"), v.Unit, v.DataType, v.Decimals);
                }

                // Variável excluída do cadastro: o histórico continua consultável com os dados gravados nele.
                return _history.MetaOf(id) is { } m ? new HistoryVariableInfo(id, m.Name, m.DeviceName, m.Unit, m.DataType, 2) : null;
            }

            return await Task.Run(() => HistoryReader.Query(_history, query, Info), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return new HistoryResult(query.From, query.To, 0, [], $"Falha ao consultar o histórico: {ex.Message}");
        }
    }

    public async Task<HistoryRawPage> ReadHistoryAsync(HistoryRawRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await Task.Run(() => HistoryReader.ReadRaw(_history, request), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return new HistoryRawPage([], request.AfterT, request.AfterRecordId, false, $"Falha ao ler o histórico: {ex.Message}");
        }
    }

    private async Task<(string Target, SqlDialect Dialect, string? Schema, IReadOnlyList<TableSpec> Specs, Func<Task<DbConnection>> Open)> StructureTargetAsync(Guid? databaseId, CancellationToken ct)
    {
        var tables = await _tables.ListAsync(ct).ConfigureAwait(false);
        var variables = (await _variables.ListAsync(ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
        if (databaseId is null)
        {
            var specs = tables.Where(t => t.DestinationId is null).Select(t => TableSpecs.Custom(t, variables, local: true)).ToList();
            return ("Histórico local", SqliteDialect.Instance, null, specs, () => Task.FromResult<DbConnection>(_history.Open()));
        }

        var database = await _databases.GetAsync(databaseId.Value, ct).ConfigureAwait(false)
                       ?? throw new InvalidOperationException("Conexão não encontrada.");
        var external = new List<TableSpec> { TableSpecs.Variables(database.VariablesTable), TableSpecs.History(database.HistoryTable) };
        external.AddRange(tables.Where(t => t.DestinationId == database.Id).Select(t => TableSpecs.Custom(t, variables, local: false)));
        return ($"{database.Name} ({database.Kind.DisplayName()})", SqlDialects.For(database.Kind), database.EffectiveSchema, external, async () =>
        {
            var connection = _connections.Create(database);
            try
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        });
    }

    private async Task RetentionLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _clock, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                var limits = await LimitsAsync(ct).ConfigureAwait(false);
                await _retention.RunCycleAsync(limits, ArchiveDirectory(), ct).ConfigureAwait(false);
                _buffer.IncrementalVacuum();
                await Task.Delay(_options.RetentionInterval, _clock, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task<StorageLimits> LimitsAsync(CancellationToken ct)
    {
        try
        {
            return StorageLimits.Read(await _settings.GetAsync(StorageLimits.SettingsKey, ct).ConfigureAwait(false));
        }
        catch (System.Text.Json.JsonException)
        {
            return new StorageLimits();
        }
    }

    private string ArchiveDirectory() => Path.Combine(Path.GetDirectoryName(_history.DatabasePath)!, "archive");

    private VariableMeta? MetaOf(Guid id) => _recorder.Plan.Meta.GetValueOrDefault(id);

    private async void OnConfigurationReloaded(object? sender, EventArgs e)
    {
        try
        {
            await ReloadAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogReloadFailed(_logger, ex);
        }
    }

    private static string? Format(object? value) => value switch
    {
        null => null,
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        double d => d.ToString("G15", CultureInfo.InvariantCulture),
        float f => f.ToString("G9", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        byte[] b => $"({b.Length} bytes)",
        _ => value.ToString(),
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Armazenamento iniciado: histórico em {History}, buffer em {Buffer}.")]
    private static partial void LogStarted(ILogger logger, string history, string buffer);

    [LoggerMessage(Level = LogLevel.Information, Message = "Estrutura aplicada em {Target}: {Count} comando(s), por {User}.")]
    private static partial void LogStructureApplied(ILogger logger, string target, int count, string user);

    [LoggerMessage(Level = LogLevel.Information, Message = "Limpeza manual do histórico por {User}: {Removed} registro(s) removido(s).")]
    private static partial void LogManualCleanup(ILogger logger, string user, long removed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compactação manual do histórico por {User}: {BeforeKb} KB → {AfterKb} KB.")]
    private static partial void LogManualCompaction(ILogger logger, string user, long beforeKb, long afterKb);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao recarregar a configuração de armazenamento.")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);
}
