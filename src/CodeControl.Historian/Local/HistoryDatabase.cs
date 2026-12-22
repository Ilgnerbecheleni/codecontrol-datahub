using System.Globalization;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodeControl.Historian.Local;

/// <summary>Dados da variável copiados para o history.db: o arquivo continua legível mesmo sem o config.db.</summary>
public sealed record VariableMeta(Guid Id, Guid DeviceId, string DeviceName, string Name, string? Description, DataType DataType, string? Unit);

public sealed record HistoryFileStats(long FileBytes, long UsedBytes, long WalBytes, double FreePagesPercent, long FreePages);

/// <summary>
/// Histórico local (history.db, modelo A normalizado), separado do config.db e do buffer.db (seção 15).
/// <list type="bullet">
/// <item>WAL: leituras (telas, exportação) não bloqueiam a gravação.</item>
/// <item>Gravação em lotes, numa transação por lote.</item>
/// <item><c>auto_vacuum = INCREMENTAL</c>: excluir registros libera páginas reutilizáveis; a limpeza devolve
/// essas páginas ao disco aos poucos (<c>incremental_vacuum</c>), sem reconstruir o arquivo inteiro.</item>
/// <item>Datas em milissegundos Unix UTC (INTEGER): compacto e rápido para filtrar por período. A visão
/// <c>HistoryView</c> mostra data, nome e qualidade legíveis para quem abre o arquivo direto.</item>
/// </list>
/// </summary>
public sealed class HistoryDatabase
{
    public const int SchemaVersion = 1;

    private readonly string _connectionString;
    private readonly Dictionary<Guid, (long Key, VariableMeta Meta)> _variableKeys = [];
    private readonly Lock _keysLock = new();

    public HistoryDatabase(string path)
    {
        DatabasePath = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = true, DefaultTimeout = 30 }.ToString();
    }

    public string DatabasePath { get; }

    /// <summary>Impede gravações durante a compactação completa (VACUUM), que precisa do arquivo só para ela.</summary>
    public SemaphoreSlim WriteGate { get; } = new(1, 1);

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA synchronous = NORMAL;");
        return connection;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var connection = Open();

        // auto_vacuum só vale se definido antes da primeira tabela; num arquivo existente é mantido o modo atual.
        if (connection.ExecuteScalar<long>("SELECT COUNT(1) FROM sqlite_master;") == 0)
        {
            connection.Execute("PRAGMA auto_vacuum = INCREMENTAL;");
        }

        connection.Execute("PRAGMA journal_mode = WAL;");
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS Meta (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Variables (
                Id INTEGER PRIMARY KEY,
                VariableUid TEXT NOT NULL UNIQUE,
                DeviceUid TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                Name TEXT NOT NULL,
                Description TEXT NULL,
                DataType TEXT NOT NULL,
                Unit TEXT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS History (
                RecordId INTEGER PRIMARY KEY,
                VariableId INTEGER NOT NULL,
                TimestampUtc INTEGER NOT NULL,
                NumericValue REAL NULL,
                IntegerValue INTEGER NULL,
                BooleanValue INTEGER NULL,
                StringValue TEXT NULL,
                Quality INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_History_Variable_Time ON History(VariableId, TimestampUtc);
            CREATE INDEX IF NOT EXISTS IX_History_Time ON History(TimestampUtc);
            CREATE VIEW IF NOT EXISTS HistoryView AS
                SELECT h.RecordId, v.DeviceName, v.Name AS VariableName,
                       strftime('%Y-%m-%d %H:%M:%f', h.TimestampUtc / 1000.0, 'unixepoch') AS TimestampUTC,
                       h.NumericValue, h.IntegerValue, h.BooleanValue, h.StringValue, v.Unit,
                       CASE h.Quality WHEN 1 THEN 'GOOD' WHEN 2 THEN 'BAD' WHEN 3 THEN 'UNCERTAIN' WHEN 4 THEN 'STALE'
                                      WHEN 5 THEN 'DISCONNECTED' WHEN 6 THEN 'DISABLED' ELSE 'WAITING' END AS Quality
                FROM History h JOIN Variables v ON v.Id = h.VariableId;
            """);
        connection.Execute("INSERT OR IGNORE INTO Meta (Key, Value) VALUES ('schema', @v);", new { v = SchemaVersion.ToString(CultureInfo.InvariantCulture) });
        LoadVariableKeys(connection);
    }

    /// <summary>Copia (ou atualiza) os dados das variáveis. Variáveis excluídas no cadastro continuam no arquivo com o histórico.</summary>
    public void SyncVariables(IReadOnlyList<VariableMeta> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        lock (_keysLock)
        {
            var changed = variables.Where(v => !_variableKeys.TryGetValue(v.Id, out var known) || known.Meta != v).ToList();
            if (changed.Count == 0)
            {
                return;
            }

            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            foreach (var v in changed)
            {
                var key = connection.ExecuteScalar<long>(
                    """
                    INSERT INTO Variables (VariableUid, DeviceUid, DeviceName, Name, Description, DataType, Unit, UpdatedAt)
                    VALUES (@uid, @device, @deviceName, @name, @description, @type, @unit, @now)
                    ON CONFLICT (VariableUid) DO UPDATE SET DeviceUid = excluded.DeviceUid, DeviceName = excluded.DeviceName,
                        Name = excluded.Name, Description = excluded.Description, DataType = excluded.DataType, Unit = excluded.Unit,
                        UpdatedAt = excluded.UpdatedAt
                    RETURNING Id;
                    """,
                    new { uid = v.Id.ToString("D"), device = v.DeviceId.ToString("D"), deviceName = v.DeviceName, name = v.Name, description = v.Description, type = v.DataType.ToString(), unit = v.Unit, now },
                    transaction);
                _variableKeys[v.Id] = (key, v);
            }

            transaction.Commit();
        }
    }

    public long? KeyOf(Guid variableId)
    {
        lock (_keysLock)
        {
            return _variableKeys.TryGetValue(variableId, out var entry) ? entry.Key : null;
        }
    }

    /// <summary>Dados da variável como gravados no histórico (servem também para variáveis já excluídas do cadastro).</summary>
    public VariableMeta? MetaOf(Guid variableId)
    {
        lock (_keysLock)
        {
            return _variableKeys.TryGetValue(variableId, out var entry) ? entry.Meta : null;
        }
    }

    public Guid? VariableOfKey(long key)
    {
        lock (_keysLock)
        {
            foreach (var (id, entry) in _variableKeys)
            {
                if (entry.Key == key)
                {
                    return id;
                }
            }
        }

        return null;
    }

    /// <summary>Grava um lote numa transação. Registros de variáveis sem cadastro sincronizado são ignorados e contados.</summary>
    public (int Written, int Skipped) Insert(IReadOnlyList<HistoryRecord> records, Func<Guid, DataType> typeOf)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(typeOf);
        if (records.Count == 0)
        {
            return (0, 0);
        }

        WriteGate.Wait();
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO History (VariableId, TimestampUtc, NumericValue, IntegerValue, BooleanValue, StringValue, Quality)
                VALUES ($v, $t, $n, $i, $b, $s, $q);
                """;
            var pv = command.Parameters.Add("$v", SqliteType.Integer);
            var pt = command.Parameters.Add("$t", SqliteType.Integer);
            var pn = command.Parameters.Add("$n", SqliteType.Real);
            var pi = command.Parameters.Add("$i", SqliteType.Integer);
            var pb = command.Parameters.Add("$b", SqliteType.Integer);
            var ps = command.Parameters.Add("$s", SqliteType.Text);
            var pq = command.Parameters.Add("$q", SqliteType.Integer);
            command.Prepare();
            int written = 0, skipped = 0;
            foreach (var record in records)
            {
                if (KeyOf(record.VariableId) is not { } key)
                {
                    skipped++;
                    continue;
                }

                var columns = HistoryColumns.From(typeOf(record.VariableId), record.Value);
                pv.Value = key;
                pt.Value = record.Timestamp.ToUnixTimeMilliseconds();
                pn.Value = (object?)columns.Numeric ?? DBNull.Value;
                pi.Value = (object?)columns.Integer ?? DBNull.Value;
                pb.Value = columns.Boolean is { } b ? (b ? 1 : 0) : DBNull.Value;
                ps.Value = (object?)columns.Text ?? DBNull.Value;
                pq.Value = (int)record.Quality;
                command.ExecuteNonQuery();
                written++;
            }

            transaction.Commit();
            return (written, skipped);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    public long CountRecords()
    {
        using var connection = Open();
        return connection.ExecuteScalar<long>("SELECT COUNT(1) FROM History;");
    }

    public (DateTimeOffset? Oldest, DateTimeOffset? Newest) Range()
    {
        using var connection = Open();
        var (min, max) = connection.QuerySingle<(long?, long?)>("SELECT MIN(TimestampUtc), MAX(TimestampUtc) FROM History;");
        return (min is { } a ? DateTimeOffset.FromUnixTimeMilliseconds(a) : null, max is { } b ? DateTimeOffset.FromUnixTimeMilliseconds(b) : null);
    }

    public HistoryFileStats FileStats()
    {
        using var connection = Open();
        var pageSize = connection.ExecuteScalar<long>("PRAGMA page_size;");
        var pages = connection.ExecuteScalar<long>("PRAGMA page_count;");
        var free = connection.ExecuteScalar<long>("PRAGMA freelist_count;");
        var wal = new FileInfo(DatabasePath + "-wal");
        return new HistoryFileStats(
            pages * pageSize,
            (pages - free) * pageSize,
            wal.Exists ? wal.Length : 0,
            pages == 0 ? 0 : free * 100.0 / pages,
            free);
    }

    /// <summary>Leituras de uma variável num período (consultas e testes; a tela de históricos chega na etapa 6).</summary>
    public IReadOnlyList<HistoryRecord> Query(Guid variableId, DateTimeOffset from, DateTimeOffset to, DataType type, int max = 10_000)
    {
        if (KeyOf(variableId) is not { } key)
        {
            return [];
        }

        using var connection = Open();
        return connection.Query<(long RecordId, long TimestampUtc, double? NumericValue, long? IntegerValue, long? BooleanValue, string? StringValue, long Quality)>(
                """
                SELECT RecordId, TimestampUtc, NumericValue, IntegerValue, BooleanValue, StringValue, Quality FROM History
                WHERE VariableId = @key AND TimestampUtc BETWEEN @from AND @to ORDER BY TimestampUtc LIMIT @max;
                """,
                new { key, from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds(), max })
            .Select(r => new HistoryRecord(
                Guid.Empty,
                variableId,
                DateTimeOffset.FromUnixTimeMilliseconds(r.TimestampUtc),
                new HistoryColumns(r.NumericValue, r.IntegerValue, r.BooleanValue is { } b ? b != 0 : null, r.StringValue).ToValue(type),
                (DataQuality)r.Quality))
            .ToList();
    }

    private void LoadVariableKeys(SqliteConnection connection)
    {
        var rows = connection.Query<(long Id, string VariableUid, string DeviceUid, string DeviceName, string Name, string? Description, string DataType, string? Unit)>(
            "SELECT Id, VariableUid, DeviceUid, DeviceName, Name, Description, DataType, Unit FROM Variables;");
        lock (_keysLock)
        {
            _variableKeys.Clear();
            foreach (var r in rows)
            {
                var meta = new VariableMeta(Guid.Parse(r.VariableUid), Guid.Parse(r.DeviceUid), r.DeviceName, r.Name, r.Description,
                    Enum.TryParse<DataType>(r.DataType, out var type) ? type : DataType.Float64, r.Unit);
                _variableKeys[meta.Id] = (r.Id, meta);
            }
        }
    }
}
