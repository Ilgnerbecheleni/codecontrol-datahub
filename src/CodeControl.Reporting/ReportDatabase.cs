using CodeControl.Contracts;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodeControl.Reporting;

/// <summary>
/// reports.db: histórico de gerações e o último horário programado já atendido de cada relatório (para retomar
/// gerações perdidas quando o serviço volta). Fica separado do config.db porque é escrito pelo motor, não pela interface.
/// </summary>
public sealed class ReportDatabase
{
    public const int MaxRuns = 5000;

    private readonly string _connectionString;

    public ReportDatabase(string path)
    {
        DatabasePath = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = true, DefaultTimeout = 30 }.ToString();
    }

    public string DatabasePath { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var c = Open();
        c.Execute("PRAGMA journal_mode = WAL;");
        c.Execute("""
            CREATE TABLE IF NOT EXISTS Runs (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ReportId TEXT NOT NULL,
                ReportName TEXT NOT NULL,
                StartedAtUtc INTEGER NOT NULL,
                FinishedAtUtc INTEGER NULL,
                Success INTEGER NOT NULL DEFAULT 0,
                Trigger TEXT NOT NULL,
                FromUtc INTEGER NOT NULL,
                ToUtc INTEGER NOT NULL,
                FilePath TEXT NULL,
                FileBytes INTEGER NOT NULL DEFAULT 0,
                Error TEXT NULL,
                Emailed INTEGER NOT NULL DEFAULT 0,
                FileRemoved INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS IX_Runs_Report ON Runs (ReportId, Id);
            CREATE TABLE IF NOT EXISTS Schedule (
                ReportId TEXT NOT NULL PRIMARY KEY,
                LastSlotUtc INTEGER NOT NULL
            );
            """);
    }

    public long Start(Guid reportId, string name, string trigger, DateTimeOffset started, DateTimeOffset from, DateTimeOffset to)
    {
        using var c = Open();
        return c.ExecuteScalar<long>(
            "INSERT INTO Runs (ReportId, ReportName, StartedAtUtc, Trigger, FromUtc, ToUtc) VALUES (@id, @name, @started, @trigger, @from, @to); SELECT last_insert_rowid();",
            new { id = reportId.ToString(), name, started = Ms(started), trigger, from = Ms(from), to = Ms(to) });
    }

    public void Finish(long runId, DateTimeOffset finished, bool success, string? filePath, long bytes, string? error, bool emailed)
    {
        using var c = Open();
        c.Execute(
            "UPDATE Runs SET FinishedAtUtc = @finished, Success = @success, FilePath = @filePath, FileBytes = @bytes, Error = @error, Emailed = @emailed WHERE Id = @runId;",
            new { runId, finished = Ms(finished), success = success ? 1 : 0, filePath, bytes, error, emailed = emailed ? 1 : 0 });
    }

    public ReportRun? Get(long runId)
    {
        using var c = Open();
        return c.QuerySingleOrDefault<RunRow>($"{Select} WHERE Id = @runId;", new { runId })?.ToRun();
    }

    public IReadOnlyList<ReportRun> Recent(int max)
    {
        using var c = Open();
        return [.. c.Query<RunRow>($"{Select} ORDER BY Id DESC LIMIT @max;", new { max }).Select(r => r.ToRun())];
    }

    /// <summary>Última geração de cada relatório (para a coluna "Última geração").</summary>
    public IReadOnlyDictionary<Guid, (DateTimeOffset At, bool Success)> LastByReport()
    {
        using var c = Open();
        return c.Query<(string ReportId, long StartedAtUtc, long Success)>(
                "SELECT ReportId, StartedAtUtc, Success FROM Runs WHERE Id IN (SELECT MAX(Id) FROM Runs GROUP BY ReportId);")
            .ToDictionary(r => Guid.Parse(r.ReportId), r => (DateTimeOffset.FromUnixTimeMilliseconds(r.StartedAtUtc), r.Success != 0));
    }

    public DateTimeOffset? LastSlot(Guid reportId)
    {
        using var c = Open();
        var ms = c.ExecuteScalar<long?>("SELECT LastSlotUtc FROM Schedule WHERE ReportId = @id;", new { id = reportId.ToString() });
        return ms is { } v ? DateTimeOffset.FromUnixTimeMilliseconds(v) : null;
    }

    public void SetLastSlot(Guid reportId, DateTimeOffset slot)
    {
        using var c = Open();
        c.Execute(
            "INSERT INTO Schedule (ReportId, LastSlotUtc) VALUES (@id, @slot) ON CONFLICT(ReportId) DO UPDATE SET LastSlotUtc = excluded.LastSlotUtc;",
            new { id = reportId.ToString(), slot = Ms(slot) });
    }

    /// <summary>Arquivos gerados por este motor que passaram do prazo de guarda do relatório (nunca outros arquivos).</summary>
    public IReadOnlyList<(long Id, string Path)> ExpiredFiles(Guid reportId, DateTimeOffset before)
    {
        using var c = Open();
        return [.. c.Query<(long Id, string Path)>(
            "SELECT Id, FilePath FROM Runs WHERE ReportId = @id AND Success = 1 AND FileRemoved = 0 AND FilePath IS NOT NULL AND StartedAtUtc < @before;",
            new { id = reportId.ToString(), before = Ms(before) })];
    }

    public void MarkRemoved(long runId)
    {
        using var c = Open();
        c.Execute("UPDATE Runs SET FileRemoved = 1 WHERE Id = @runId;", new { runId });
    }

    /// <summary>Mantém só as últimas gerações no histórico (os arquivos seguem a regra de guarda de cada relatório).</summary>
    public void Prune()
    {
        using var c = Open();
        c.Execute("DELETE FROM Runs WHERE Id <= (SELECT MAX(Id) FROM Runs) - @max AND (FileRemoved = 1 OR Success = 0);", new { max = MaxRuns });
    }

    /// <summary>Gerações que ficaram "em andamento" porque o processo parou no meio.</summary>
    public void CloseInterrupted(DateTimeOffset now)
    {
        using var c = Open();
        c.Execute(
            "UPDATE Runs SET FinishedAtUtc = @now, Success = 0, Error = 'Geração interrompida: o serviço foi encerrado antes de terminar.' WHERE FinishedAtUtc IS NULL;",
            new { now = Ms(now) });
    }

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private const string Select = "SELECT Id, ReportId, ReportName, StartedAtUtc, FinishedAtUtc, Success, Trigger, FromUtc, ToUtc, FilePath, FileBytes, Error, Emailed, FileRemoved FROM Runs";

    private sealed class RunRow
    {
        public long Id { get; set; }

        public string ReportId { get; set; } = string.Empty;

        public string ReportName { get; set; } = string.Empty;

        public long StartedAtUtc { get; set; }

        public long? FinishedAtUtc { get; set; }

        public long Success { get; set; }

        public string Trigger { get; set; } = string.Empty;

        public long FromUtc { get; set; }

        public long ToUtc { get; set; }

        public string? FilePath { get; set; }

        public long FileBytes { get; set; }

        public string? Error { get; set; }

        public long Emailed { get; set; }

        public long FileRemoved { get; set; }

        public ReportRun ToRun() => new(
            Id,
            Guid.Parse(ReportId),
            ReportName,
            DateTimeOffset.FromUnixTimeMilliseconds(StartedAtUtc),
            FinishedAtUtc is { } f ? DateTimeOffset.FromUnixTimeMilliseconds(f) : null,
            Success != 0,
            Trigger,
            DateTimeOffset.FromUnixTimeMilliseconds(FromUtc),
            DateTimeOffset.FromUnixTimeMilliseconds(ToUtc),
            FileRemoved != 0 ? null : FilePath,
            FileBytes,
            FileRemoved != 0 && Error is null ? "Arquivo removido pelo prazo de guarda." : Error,
            Emailed != 0);
    }
}
