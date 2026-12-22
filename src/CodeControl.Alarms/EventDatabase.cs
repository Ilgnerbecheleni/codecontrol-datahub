using CodeControl.Contracts;
using CodeControl.Core.Alarms;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodeControl.Alarms;

/// <summary>Alarme da lista de ativos como fica gravado (para voltar igual depois de reiniciar o motor).</summary>
public sealed record StoredActiveAlarm(Guid AlarmId, AlarmState State, DateTimeOffset ActivatedAt, double? Value, DateTimeOffset? NormalizedAt, DateTimeOffset? AcknowledgedAt, string? AcknowledgedBy);

/// <summary>Notificação a enviar.</summary>
public sealed record OutboxItem(long Id, string Channel, string Recipients, string Subject, string Body, long Attempts, string? AttachmentPath);

/// <summary>
/// Banco de eventos (events.db), separado do config.db e do histórico: eventos de alarme, lista de alarmes ativos
/// e fila de notificações com as tentativas de envio. SQLite em WAL; horários em ms Unix UTC.
/// </summary>
public sealed class EventDatabase
{
    private readonly string _connectionString;

    public EventDatabase(string path)
    {
        DatabasePath = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = true, DefaultTimeout = 30 }.ToString();
    }

    public string DatabasePath { get; }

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
        using var c = Open();
        c.Execute("PRAGMA journal_mode = WAL;");
        c.Execute("""
            CREATE TABLE IF NOT EXISTS AlarmEvents (
                Id INTEGER PRIMARY KEY,
                AlarmUid TEXT NOT NULL,
                AlarmName TEXT NOT NULL,
                Kind TEXT NOT NULL,
                Priority INTEGER NOT NULL,
                Type TEXT NOT NULL,
                TimestampUtc INTEGER NOT NULL,
                Source TEXT NOT NULL,
                Value TEXT NULL,
                LimitText TEXT NULL,
                UserName TEXT NULL,
                DurationMs INTEGER NULL,
                Message TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_AlarmEvents_Time ON AlarmEvents(TimestampUtc);
            CREATE INDEX IF NOT EXISTS IX_AlarmEvents_Alarm ON AlarmEvents(AlarmUid, TimestampUtc);

            CREATE TABLE IF NOT EXISTS ActiveAlarms (
                AlarmUid TEXT NOT NULL PRIMARY KEY,
                State TEXT NOT NULL,
                ActivatedAtUtc INTEGER NOT NULL,
                Value REAL NULL,
                NormalizedAtUtc INTEGER NULL,
                AcknowledgedAtUtc INTEGER NULL,
                AcknowledgedBy TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS Outbox (
                Id INTEGER PRIMARY KEY,
                CreatedAtUtc INTEGER NOT NULL,
                Channel TEXT NOT NULL,
                Recipients TEXT NOT NULL,
                Subject TEXT NOT NULL,
                Body TEXT NOT NULL,
                Status TEXT NOT NULL,
                Attempts INTEGER NOT NULL DEFAULT 0,
                LastAttemptUtc INTEGER NULL,
                NextAttemptUtc INTEGER NULL,
                SentAtUtc INTEGER NULL,
                LastError TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Outbox_Pending ON Outbox(Status, NextAttemptUtc);

            CREATE TABLE IF NOT EXISTS OutboxAttempts (
                Id INTEGER PRIMARY KEY,
                OutboxId INTEGER NOT NULL,
                AttemptUtc INTEGER NOT NULL,
                Success INTEGER NOT NULL,
                Error TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_OutboxAttempts_Outbox ON OutboxAttempts(OutboxId);

            CREATE VIEW IF NOT EXISTS AlarmEventsView AS
                SELECT Id, datetime(TimestampUtc / 1000, 'unixepoch') AS DataHoraUtc, AlarmName AS Alarme, Type AS Evento,
                       Priority AS Prioridade, Source AS Origem, Value AS Valor, UserName AS Usuario, Message AS Mensagem
                FROM AlarmEvents;
            """);

        // Coluna nova (0.8): anexo dos relatórios programados. Bancos antigos ganham a coluna sem perder nada.
        if (!c.Query<string>("SELECT name FROM pragma_table_info('Outbox');").Contains("AttachmentPath", StringComparer.OrdinalIgnoreCase))
        {
            c.Execute("ALTER TABLE Outbox ADD COLUMN AttachmentPath TEXT NULL;");
        }
    }

    public static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    public static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    public static DateTimeOffset? At(long? ms) => ms is { } v ? At(v) : null;

    // ---------- Eventos ----------

    public static long AddEvent(SqliteConnection c, SqliteTransaction? tx, AlarmEventRecord e) =>
        c.ExecuteScalar<long>(
            """
            INSERT INTO AlarmEvents (AlarmUid, AlarmName, Kind, Priority, Type, TimestampUtc, Source, Value, LimitText, UserName, DurationMs, Message)
            VALUES (@AlarmUid, @AlarmName, @Kind, @Priority, @Type, @Ts, @Source, @Value, @Limit, @User, @DurationMs, @Message);
            SELECT last_insert_rowid();
            """,
            new
            {
                AlarmUid = e.AlarmId.ToString(),
                e.AlarmName,
                Kind = e.Kind.ToString(),
                Priority = (int)e.Priority,
                Type = e.Type.ToString(),
                Ts = Ms(e.Timestamp),
                e.Source,
                e.Value,
                e.Limit,
                e.User,
                e.DurationMs,
                e.Message,
            },
            tx);

    public AlarmEventPage QueryEvents(AlarmEventQuery q)
    {
        var max = Math.Clamp(q.Max <= 0 ? 1000 : q.Max, 1, 20000);
        using var c = Open();
        var rows = c.Query<EventRow>(
            """
            SELECT Id, AlarmUid, AlarmName, Kind, Priority, Type, TimestampUtc, Source, Value, LimitText, UserName, DurationMs, Message
            FROM AlarmEvents
            WHERE TimestampUtc >= @from AND TimestampUtc <= @to
              AND (@minPriority IS NULL OR Priority >= @minPriority)
              AND (@type IS NULL OR Type = @type)
              AND (@alarm IS NULL OR AlarmUid = @alarm)
              AND (@search IS NULL OR AlarmName LIKE @search ESCAPE '\' OR Source LIKE @search ESCAPE '\' OR Message LIKE @search ESCAPE '\' OR UserName LIKE @search ESCAPE '\')
            ORDER BY TimestampUtc DESC, Id DESC
            LIMIT @limit;
            """,
            new
            {
                from = Ms(q.From),
                to = Ms(q.To),
                minPriority = q.MinPriority is { } p ? (int?)p : null,
                type = q.Type?.ToString(),
                alarm = q.AlarmId?.ToString(),
                search = string.IsNullOrWhiteSpace(q.Search) ? null : "%" + q.Search.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%",
                limit = max + 1,
            }).ToList();
        var truncated = rows.Count > max;
        return new AlarmEventPage([.. rows.Take(max).Select(r => r.ToRecord())], truncated);
    }

    public long CountEvents()
    {
        using var c = Open();
        return c.ExecuteScalar<long>("SELECT COUNT(1) FROM AlarmEvents;");
    }

    /// <summary>Limpeza do histórico de eventos (nunca mexe na lista de ativos nem no cadastro).</summary>
    public int DeleteEventsOlderThan(DateTimeOffset limit)
    {
        using var c = Open();
        var deleted = c.Execute("DELETE FROM AlarmEvents WHERE TimestampUtc < @t;", new { t = Ms(limit) });
        deleted += c.Execute("DELETE FROM OutboxAttempts WHERE OutboxId IN (SELECT Id FROM Outbox WHERE Status <> 'Pending' AND CreatedAtUtc < @t);", new { t = Ms(limit) });
        deleted += c.Execute("DELETE FROM Outbox WHERE Status <> 'Pending' AND CreatedAtUtc < @t;", new { t = Ms(limit) });
        return deleted;
    }

    // ---------- Ativos ----------

    public IReadOnlyList<StoredActiveAlarm> LoadActive()
    {
        using var c = Open();
        return [.. c.Query<ActiveRow>("SELECT AlarmUid, State, ActivatedAtUtc, Value, NormalizedAtUtc, AcknowledgedAtUtc, AcknowledgedBy FROM ActiveAlarms;")
            .Select(r => new StoredActiveAlarm(Guid.Parse(r.AlarmUid), Enum.Parse<AlarmState>(r.State), At(r.ActivatedAtUtc), r.Value, At(r.NormalizedAtUtc), At(r.AcknowledgedAtUtc), r.AcknowledgedBy))];
    }

    public static void SaveActive(SqliteConnection c, SqliteTransaction? tx, AlarmTracker t)
    {
        if (t.State is not { } state || t.ActivatedAt is not { } activated)
        {
            c.Execute("DELETE FROM ActiveAlarms WHERE AlarmUid = @id;", new { id = t.Definition.Id.ToString() }, tx);
            return;
        }

        c.Execute(
            """
            INSERT INTO ActiveAlarms (AlarmUid, State, ActivatedAtUtc, Value, NormalizedAtUtc, AcknowledgedAtUtc, AcknowledgedBy)
            VALUES (@id, @state, @activated, @value, @normalized, @acked, @by)
            ON CONFLICT(AlarmUid) DO UPDATE SET State = excluded.State, ActivatedAtUtc = excluded.ActivatedAtUtc, Value = excluded.Value,
                NormalizedAtUtc = excluded.NormalizedAtUtc, AcknowledgedAtUtc = excluded.AcknowledgedAtUtc, AcknowledgedBy = excluded.AcknowledgedBy;
            """,
            new
            {
                id = t.Definition.Id.ToString(),
                state = state.ToString(),
                activated = Ms(activated),
                value = t.ValueAtActivation,
                normalized = t.NormalizedAt is { } n ? Ms(n) : (long?)null,
                acked = t.AcknowledgedAt is { } a ? Ms(a) : (long?)null,
                by = t.AcknowledgedBy,
            },
            tx);
    }

    public static void RemoveActive(SqliteConnection c, SqliteTransaction? tx, Guid alarmId) =>
        c.Execute("DELETE FROM ActiveAlarms WHERE AlarmUid = @id;", new { id = alarmId.ToString() }, tx);

    // ---------- Fila de notificações ----------

    public static long Enqueue(SqliteConnection c, SqliteTransaction? tx, string channel, string recipients, string subject, string body, DateTimeOffset now, string? attachmentPath = null) =>
        c.ExecuteScalar<long>(
            "INSERT INTO Outbox (CreatedAtUtc, Channel, Recipients, Subject, Body, Status, NextAttemptUtc, AttachmentPath) VALUES (@now, @channel, @recipients, @subject, @body, 'Pending', @now, @attachmentPath); SELECT last_insert_rowid();",
            new { now = Ms(now), channel, recipients, subject, body, attachmentPath },
            tx);

    /// <summary>Envio avulso (ex.: relatório programado), fora de uma transação de alarme.</summary>
    public long Enqueue(string channel, string recipients, string subject, string body, DateTimeOffset now, string? attachmentPath)
    {
        using var c = Open();
        return Enqueue(c, null, channel, recipients, subject, body, now, attachmentPath);
    }

    public IReadOnlyList<OutboxItem> DuePending(DateTimeOffset now, int max)
    {
        using var c = Open();
        return [.. c.Query<OutboxItem>(
            "SELECT Id, Channel, Recipients, Subject, Body, Attempts, AttachmentPath FROM Outbox WHERE Status = 'Pending' AND (NextAttemptUtc IS NULL OR NextAttemptUtc <= @now) ORDER BY Id LIMIT @max;",
            new { now = Ms(now), max })];
    }

    public int CountSentSince(DateTimeOffset since)
    {
        using var c = Open();
        return c.ExecuteScalar<int>("SELECT COUNT(1) FROM Outbox WHERE Status = 'Sent' AND SentAtUtc >= @t;", new { t = Ms(since) });
    }

    public void RecordAttempt(long id, DateTimeOffset now, bool success, string? error, NotificationStatus status, DateTimeOffset? next)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        c.Execute("INSERT INTO OutboxAttempts (OutboxId, AttemptUtc, Success, Error) VALUES (@id, @now, @ok, @error);", new { id, now = Ms(now), ok = success ? 1 : 0, error }, tx);
        c.Execute(
            """
            UPDATE Outbox SET Attempts = Attempts + 1, LastAttemptUtc = @now, Status = @status, NextAttemptUtc = @next,
                SentAtUtc = CASE WHEN @ok = 1 THEN @now ELSE SentAtUtc END, LastError = @error
            WHERE Id = @id;
            """,
            new { id, now = Ms(now), status = status.ToString(), next = next is { } n ? Ms(n) : (long?)null, ok = success ? 1 : 0, error },
            tx);
        tx.Commit();
    }

    /// <summary>Adia sem contar tentativa (limite por hora): o item continua pendente, nada é descartado.</summary>
    public void Postpone(long id, DateTimeOffset next)
    {
        using var c = Open();
        c.Execute("UPDATE Outbox SET NextAttemptUtc = @next WHERE Id = @id AND Status = 'Pending';", new { id, next = Ms(next) });
    }

    public int RequeueFailed(DateTimeOffset now)
    {
        using var c = Open();
        return c.Execute("UPDATE Outbox SET Status = 'Pending', Attempts = 0, NextAttemptUtc = @now WHERE Status = 'Failed';", new { now = Ms(now) });
    }

    public IReadOnlyList<NotificationRecord> ListNotifications(int max)
    {
        using var c = Open();
        return [.. c.Query<OutboxRow>(
            "SELECT Id, CreatedAtUtc, Channel, Recipients, Subject, Status, Attempts, LastAttemptUtc, NextAttemptUtc, SentAtUtc, LastError FROM Outbox ORDER BY Id DESC LIMIT @max;",
            new { max }).Select(r => new NotificationRecord(
                r.Id, At(r.CreatedAtUtc), r.Channel, r.Recipients, r.Subject, Enum.Parse<NotificationStatus>(r.Status), (int)r.Attempts,
                At(r.LastAttemptUtc), r.Status == nameof(NotificationStatus.Pending) ? At(r.NextAttemptUtc) : null, At(r.SentAtUtc), r.LastError))];
    }

    public (int Pending, int Failed) CountNotifications()
    {
        using var c = Open();
        var pending = c.ExecuteScalar<int>("SELECT COUNT(1) FROM Outbox WHERE Status = 'Pending';");
        var failed = c.ExecuteScalar<int>("SELECT COUNT(1) FROM Outbox WHERE Status = 'Failed';");
        return (pending, failed);
    }

    private sealed class EventRow
    {
        public long Id { get; set; }

        public string AlarmUid { get; set; } = string.Empty;

        public string AlarmName { get; set; } = string.Empty;

        public string Kind { get; set; } = string.Empty;

        public long Priority { get; set; }

        public string Type { get; set; } = string.Empty;

        public long TimestampUtc { get; set; }

        public string Source { get; set; } = string.Empty;

        public string? Value { get; set; }

        public string? LimitText { get; set; }

        public string? UserName { get; set; }

        public long? DurationMs { get; set; }

        public string? Message { get; set; }

        public AlarmEventRecord ToRecord() => new(
            Id, Guid.Parse(AlarmUid), AlarmName,
            Enum.TryParse<AlarmKind>(Kind, out var k) ? k : AlarmKind.High,
            Enum.IsDefined((AlarmPriority)Priority) ? (AlarmPriority)Priority : AlarmPriority.Medium,
            Enum.Parse<AlarmEventType>(Type), At(TimestampUtc), Source, Value, LimitText, UserName, DurationMs, Message);
    }

    private sealed class ActiveRow
    {
        public string AlarmUid { get; set; } = string.Empty;

        public string State { get; set; } = string.Empty;

        public long ActivatedAtUtc { get; set; }

        public double? Value { get; set; }

        public long? NormalizedAtUtc { get; set; }

        public long? AcknowledgedAtUtc { get; set; }

        public string? AcknowledgedBy { get; set; }
    }

    private sealed class OutboxRow
    {
        public long Id { get; set; }

        public long CreatedAtUtc { get; set; }

        public string Channel { get; set; } = string.Empty;

        public string Recipients { get; set; } = string.Empty;

        public string Subject { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public long Attempts { get; set; }

        public long? LastAttemptUtc { get; set; }

        public long? NextAttemptUtc { get; set; }

        public long? SentAtUtc { get; set; }

        public string? LastError { get; set; }
    }
}
