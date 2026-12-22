using CodeControl.Runtime.Buffering;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodeControl.Historian.Local;

/// <summary>
/// buffer.db: registros pendentes de cada destino (store and forward, seção 19), separado do histórico.
/// <list type="bullet">
/// <item>Cada item tem destino, chave do alvo (histórico ou tabela), RecordId e horário original.</item>
/// <item><c>UNIQUE(Destination, RecordId)</c>: o mesmo registro nunca entra duas vezes no buffer.</item>
/// <item>Itens só saem com <see cref="Remove"/>, depois da confirmação do destino; descartes por capacidade
/// ou retenção são contados por destino na tabela Counters (nunca perda silenciosa).</item>
/// </list>
/// </summary>
public sealed class BufferDatabase : IOfflineBuffer
{
    private readonly string _connectionString;
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public BufferDatabase(string path)
    {
        DatabasePath = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = true, DefaultTimeout = 30 }.ToString();
    }

    public string DatabasePath { get; }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var connection = Open();
        if (connection.ExecuteScalar<long>("SELECT COUNT(1) FROM sqlite_master;") == 0)
        {
            connection.Execute("PRAGMA auto_vacuum = INCREMENTAL;");
        }

        connection.Execute("PRAGMA journal_mode = WAL;");
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS Pending (
                Seq INTEGER PRIMARY KEY AUTOINCREMENT,
                Destination TEXT NOT NULL,
                TargetKey TEXT NOT NULL,
                RecordId TEXT NOT NULL,
                TimestampUtc INTEGER NOT NULL,
                Payload TEXT NOT NULL,
                UNIQUE (Destination, RecordId)
            );
            CREATE INDEX IF NOT EXISTS IX_Pending_Destination ON Pending(Destination, TargetKey, Seq);
            CREATE TABLE IF NOT EXISTS Counters (
                Destination TEXT NOT NULL PRIMARY KEY,
                Discarded INTEGER NOT NULL DEFAULT 0
            );
            """);
        lock (_lock)
        {
            _counts.Clear();
            foreach (var (destination, count) in connection.Query<(string, long)>("SELECT Destination, COUNT(1) FROM Pending GROUP BY Destination;"))
            {
                _counts[destination] = count;
            }
        }
    }

    public long FileBytes()
    {
        var file = new FileInfo(DatabasePath);
        var wal = new FileInfo(DatabasePath + "-wal");
        return (file.Exists ? file.Length : 0) + (wal.Exists ? wal.Length : 0);
    }

    public BufferEnqueueResult Enqueue(string destination, IReadOnlyList<BufferEntry> entries, BufferLimits limits)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(limits);
        if (entries.Count == 0)
        {
            return new BufferEnqueueResult(0, 0);
        }

        lock (_lock)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var current = _counts.GetValueOrDefault(destination);
            var toWrite = entries;
            long discarded = 0;
            var overflow = current + entries.Count - limits.MaxRecords;
            if (overflow > 0)
            {
                if (limits.DiscardOldest)
                {
                    var fromBuffer = Math.Min(overflow, current);
                    if (fromBuffer > 0)
                    {
                        discarded += connection.Execute(
                            "DELETE FROM Pending WHERE Seq IN (SELECT Seq FROM Pending WHERE Destination = @destination ORDER BY Seq LIMIT @n);",
                            new { destination, n = fromBuffer },
                            transaction);
                        current -= fromBuffer;
                    }

                    // Lote maior que a capacidade inteira: ficam só os mais novos do próprio lote.
                    var excessInBatch = overflow - fromBuffer;
                    if (excessInBatch > 0)
                    {
                        toWrite = entries.Skip((int)excessInBatch).ToList();
                        discarded += excessInBatch;
                    }
                }
                else
                {
                    var room = (int)Math.Max(0, limits.MaxRecords - current);
                    discarded += entries.Count - room;
                    toWrite = entries.Take(room).ToList();
                }
            }

            var accepted = 0;
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT OR IGNORE INTO Pending (Destination, TargetKey, RecordId, TimestampUtc, Payload) VALUES ($d, $k, $r, $t, $p);";
                var pd = command.Parameters.Add("$d", SqliteType.Text);
                var pk = command.Parameters.Add("$k", SqliteType.Text);
                var pr = command.Parameters.Add("$r", SqliteType.Text);
                var pt = command.Parameters.Add("$t", SqliteType.Integer);
                var pp = command.Parameters.Add("$p", SqliteType.Text);
                command.Prepare();
                foreach (var entry in toWrite)
                {
                    pd.Value = destination;
                    pk.Value = entry.TargetKey;
                    pr.Value = entry.RecordId.ToString("D");
                    pt.Value = entry.Timestamp.ToUnixTimeMilliseconds();
                    pp.Value = entry.Payload;
                    accepted += command.ExecuteNonQuery();
                }
            }

            if (discarded > 0)
            {
                AddDiscarded(connection, transaction, destination, discarded);
            }

            transaction.Commit();
            _counts[destination] = current + accepted;
            return new BufferEnqueueResult(accepted, discarded);
        }
    }

    public IReadOnlyList<BufferedItem> Peek(string destination, int max, string? targetKey = null)
    {
        using var connection = Open();
        return connection.Query<(long Seq, string TargetKey, string RecordId, long TimestampUtc, string Payload)>(
                targetKey is null
                    ? "SELECT Seq, TargetKey, RecordId, TimestampUtc, Payload FROM Pending WHERE Destination = @destination ORDER BY Seq LIMIT @max;"
                    : "SELECT Seq, TargetKey, RecordId, TimestampUtc, Payload FROM Pending WHERE Destination = @destination AND TargetKey = @targetKey ORDER BY Seq LIMIT @max;",
                new { destination, targetKey, max })
            .Select(r => new BufferedItem(r.Seq, destination, r.TargetKey, Guid.Parse(r.RecordId), DateTimeOffset.FromUnixTimeMilliseconds(r.TimestampUtc), r.Payload))
            .ToList();
    }

    public IReadOnlyList<string> TargetKeys(string destination)
    {
        using var connection = Open();
        return connection.Query<string>("SELECT DISTINCT TargetKey FROM Pending WHERE Destination = @destination;", new { destination }).ToList();
    }

    public void Remove(string destination, IReadOnlyList<long> sequences)
    {
        ArgumentNullException.ThrowIfNull(sequences);
        if (sequences.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var removed = 0;
            foreach (var chunk in sequences.Chunk(500))
            {
                removed += connection.Execute("DELETE FROM Pending WHERE Destination = @destination AND Seq IN @chunk;", new { destination, chunk }, transaction);
            }

            transaction.Commit();
            _counts[destination] = Math.Max(0, _counts.GetValueOrDefault(destination) - removed);
        }
    }

    public long Count(string destination)
    {
        lock (_lock)
        {
            return _counts.GetValueOrDefault(destination);
        }
    }

    public long Expire(string destination, DateTimeOffset olderThan)
    {
        lock (_lock)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var removed = connection.Execute(
                "DELETE FROM Pending WHERE Destination = @destination AND TimestampUtc < @cutoff;",
                new { destination, cutoff = olderThan.ToUnixTimeMilliseconds() },
                transaction);
            if (removed > 0)
            {
                AddDiscarded(connection, transaction, destination, removed);
            }

            transaction.Commit();
            _counts[destination] = Math.Max(0, _counts.GetValueOrDefault(destination) - removed);
            return removed;
        }
    }

    public long Discarded(string destination)
    {
        using var connection = Open();
        return connection.ExecuteScalar<long?>("SELECT Discarded FROM Counters WHERE Destination = @destination;", new { destination }) ?? 0;
    }

    /// <summary>Remove os pendentes de um destino excluído do cadastro (chamado só por ação explícita do operador).</summary>
    public long Purge(string destination)
    {
        lock (_lock)
        {
            using var connection = Open();
            var removed = connection.Execute("DELETE FROM Pending WHERE Destination = @destination;", new { destination });
            _counts.Remove(destination);
            return removed;
        }
    }

    public IReadOnlyList<string> Destinations()
    {
        lock (_lock)
        {
            return _counts.Where(kv => kv.Value > 0).Select(kv => kv.Key).ToList();
        }
    }

    public void IncrementalVacuum()
    {
        using var connection = Open();
        connection.Execute("PRAGMA incremental_vacuum; PRAGMA wal_checkpoint(TRUNCATE);");
    }

    private static void AddDiscarded(SqliteConnection connection, SqliteTransaction transaction, string destination, long count) =>
        connection.Execute(
            "INSERT INTO Counters (Destination, Discarded) VALUES (@destination, @count) ON CONFLICT (Destination) DO UPDATE SET Discarded = Discarded + excluded.Discarded;",
            new { destination, count },
            transaction);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA synchronous = NORMAL;");
        return connection;
    }
}
