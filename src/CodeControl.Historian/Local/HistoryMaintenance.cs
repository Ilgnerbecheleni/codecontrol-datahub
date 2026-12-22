using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodeControl.Historian.Local;

/// <summary>
/// Operações de limpeza do history.db, sempre em lotes pequenos (seção 15): cada lote é uma transação curta,
/// então a gravação de novas leituras continua entre um lote e outro. Só a tabela History e as tabelas
/// personalizadas são limpas: o cadastro de variáveis copiado no arquivo nunca é apagado.
/// </summary>
public sealed class HistoryMaintenance(HistoryDatabase db)
{
    /// <summary>Pausa entre lotes, para a gravação e as consultas não esperarem pela limpeza.</summary>
    public static readonly TimeSpan BatchPause = TimeSpan.FromMilliseconds(20);

    public async Task<long> DeleteOlderThanAsync(DateTimeOffset cutoff, IReadOnlyCollection<long> exceptKeys, int batch, CancellationToken ct)
    {
        var exclude = exceptKeys.Count == 0 ? string.Empty : $" AND VariableId NOT IN ({string.Join(',', exceptKeys)})";
        return await DeleteInBatchesAsync(
            $"DELETE FROM History WHERE RecordId IN (SELECT RecordId FROM History WHERE TimestampUtc < @cutoff{exclude} LIMIT @batch);",
            new { cutoff = cutoff.ToUnixTimeMilliseconds(), batch },
            ct).ConfigureAwait(false);
    }

    public Task<long> DeleteVariableOlderThanAsync(long key, DateTimeOffset cutoff, int batch, CancellationToken ct) =>
        DeleteInBatchesAsync(
            "DELETE FROM History WHERE RecordId IN (SELECT RecordId FROM History WHERE VariableId = @key AND TimestampUtc < @cutoff LIMIT @batch);",
            new { key, cutoff = cutoff.ToUnixTimeMilliseconds(), batch },
            ct);

    /// <summary>Mantém só os <paramref name="maxRecords"/> registros mais recentes da variável.</summary>
    public async Task<long> TrimVariableAsync(long key, long maxRecords, int batch, CancellationToken ct)
    {
        long count;
        using (var connection = db.Open())
        {
            count = connection.ExecuteScalar<long>("SELECT COUNT(1) FROM History WHERE VariableId = @key;", new { key });
        }

        var excess = count - maxRecords;
        long deleted = 0;
        while (excess - deleted > 0)
        {
            ct.ThrowIfCancellationRequested();
            var take = (int)Math.Min(batch, excess - deleted);
            using (var connection = db.Open())
            {
                deleted += connection.Execute(
                    "DELETE FROM History WHERE RecordId IN (SELECT RecordId FROM History WHERE VariableId = @key ORDER BY TimestampUtc LIMIT @take);",
                    new { key, take });
            }

            await Task.Delay(BatchPause, ct).ConfigureAwait(false);
        }

        return deleted;
    }

    /// <summary>Exclui até <paramref name="count"/> registros mais antigos (ordem de gravação).</summary>
    public async Task<long> DeleteOldestAsync(long count, int batch, CancellationToken ct)
    {
        long deleted = 0;
        while (deleted < count)
        {
            ct.ThrowIfCancellationRequested();
            var take = (int)Math.Min(batch, count - deleted);
            int n;
            using (var connection = db.Open())
            {
                n = connection.Execute("DELETE FROM History WHERE RecordId IN (SELECT RecordId FROM History ORDER BY RecordId LIMIT @take);", new { take });
            }

            if (n == 0)
            {
                break;
            }

            deleted += n;
            await Task.Delay(BatchPause, ct).ConfigureAwait(false);
        }

        return deleted;
    }

    /// <summary>
    /// Arquiva e depois exclui até <paramref name="count"/> registros mais antigos. Para cada lote: copia para o
    /// arquivo de arquivo (history-archive-AAAAMM.db), confere quantidade e soma das chaves e só então exclui do
    /// histórico. Se a conferência falhar, nada é excluído e a operação para com erro.
    /// </summary>
    public async Task<long> ArchiveOldestAsync(long count, int batch, string archiveDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(archiveDirectory);
        long archived = 0;
        while (archived < count)
        {
            ct.ThrowIfCancellationRequested();
            var take = (int)Math.Min(batch, count - archived);
            using var connection = db.Open();
            var range = connection.QuerySingleOrDefault<(long? Min, long? Max, long? FirstTime)>(
                """
                SELECT MIN(RecordId), MAX(RecordId), MIN(TimestampUtc) FROM
                    (SELECT RecordId, TimestampUtc FROM History ORDER BY RecordId LIMIT @take);
                """,
                new { take });
            if (range.Min is not { } min || range.Max is not { } max)
            {
                break;
            }

            var month = DateTimeOffset.FromUnixTimeMilliseconds(range.FirstTime ?? 0).ToString("yyyyMM", CultureInfo.InvariantCulture);
            var path = Path.Combine(archiveDirectory, $"history-archive-{month}.db");
            CopyToArchive(connection, path, min, max);
            using (var transaction = connection.BeginTransaction())
            {
                archived += connection.Execute("DELETE FROM History WHERE RecordId BETWEEN @min AND @max;", new { min, max }, transaction);
                transaction.Commit();
            }

            await Task.Delay(BatchPause, ct).ConfigureAwait(false);
        }

        return archived;
    }

    public Task<long> DeleteCustomOlderThanAsync(string table, DateTimeOffset cutoff, int batch, CancellationToken ct)
    {
        var quoted = External.SqliteDialect.Instance.Quote(table);
        return DeleteInBatchesAsync(
            $"DELETE FROM {quoted} WHERE RecordId IN (SELECT RecordId FROM {quoted} WHERE DateTimeUTC < @cutoff LIMIT @batch);",
            new { cutoff = cutoff.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), batch },
            ct);
    }

    /// <summary>Devolve ao disco as páginas livres (rápido, não reconstrói o arquivo).</summary>
    public void IncrementalVacuum()
    {
        using var connection = db.Open();
        connection.Execute("PRAGMA incremental_vacuum;");
    }

    /// <summary>Copia o WAL para o arquivo principal e o reduz a zero.</summary>
    public void Checkpoint()
    {
        using var connection = db.Open();
        connection.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
    }

    /// <summary>Compactação completa: reconstrói o arquivo. Bloqueia gravações durante a operação.</summary>
    public async Task VacuumAsync(CancellationToken ct)
    {
        await db.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var connection = db.Open();
            connection.Execute("VACUUM;", commandTimeout: 3600);
            connection.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
        }
        finally
        {
            db.WriteGate.Release();
        }
    }

    private static void CopyToArchive(SqliteConnection connection, string path, long min, long max)
    {
        connection.Execute("ATTACH DATABASE @path AS arch;", new { path });
        try
        {
            connection.Execute("""
                CREATE TABLE IF NOT EXISTS arch.Variables (
                    Id INTEGER PRIMARY KEY, VariableUid TEXT NOT NULL UNIQUE, DeviceUid TEXT NOT NULL, DeviceName TEXT NOT NULL,
                    Name TEXT NOT NULL, Description TEXT NULL, DataType TEXT NOT NULL, Unit TEXT NULL, UpdatedAt TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS arch.History (
                    RecordId INTEGER PRIMARY KEY, VariableId INTEGER NOT NULL, TimestampUtc INTEGER NOT NULL, NumericValue REAL NULL,
                    IntegerValue INTEGER NULL, BooleanValue INTEGER NULL, StringValue TEXT NULL, Quality INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS arch.IX_History_Variable_Time ON History(VariableId, TimestampUtc);
                """);
            using (var transaction = connection.BeginTransaction())
            {
                connection.Execute(
                    "INSERT OR REPLACE INTO arch.Variables SELECT * FROM main.Variables WHERE Id IN (SELECT DISTINCT VariableId FROM main.History WHERE RecordId BETWEEN @min AND @max);",
                    new { min, max },
                    transaction);
                connection.Execute(
                    "INSERT OR IGNORE INTO arch.History SELECT * FROM main.History WHERE RecordId BETWEEN @min AND @max;",
                    new { min, max },
                    transaction);
                transaction.Commit();
            }

            var source = connection.QuerySingle<(long Count, double Sum)>("SELECT COUNT(1), TOTAL(RecordId) FROM main.History WHERE RecordId BETWEEN @min AND @max;", new { min, max });
            var copy = connection.QuerySingle<(long Count, double Sum)>("SELECT COUNT(1), TOTAL(RecordId) FROM arch.History WHERE RecordId BETWEEN @min AND @max;", new { min, max });
            if (source.Count != copy.Count || !source.Sum.Equals(copy.Sum))
            {
                throw new InvalidOperationException(
                    $"Conferência do arquivo '{Path.GetFileName(path)}' falhou ({copy.Count} de {source.Count} registros). Nada foi excluído do histórico.");
            }
        }
        finally
        {
            connection.Execute("DETACH DATABASE arch;");
        }
    }

    private async Task<long> DeleteInBatchesAsync(string sql, object parameters, CancellationToken ct)
    {
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n;
            using (var connection = db.Open())
            {
                n = connection.Execute(sql, parameters);
            }

            total += n;
            if (n == 0)
            {
                return total;
            }

            await Task.Delay(BatchPause, ct).ConfigureAwait(false);
        }
    }
}
