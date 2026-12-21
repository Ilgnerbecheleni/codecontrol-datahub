using CodeControl.Core.Abstractions;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

public sealed class AuditRepository(ConfigDatabase db) : IAuditRepository
{
    public Task AddAsync(AuditEntry entry, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                "INSERT INTO AuditLog (Timestamp, UserName, Action, EntityType, EntityId, Details) VALUES (@Timestamp, @UserName, @Action, @EntityType, @EntityId, @Details);",
                new { Timestamp = entry.Timestamp.ToDb(), entry.UserName, entry.Action, entry.EntityType, entry.EntityId, entry.Details }),
            ct);

    public Task<IReadOnlyList<AuditEntry>> ListRecentAsync(int limit, CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<AuditEntry>>(
            c => c.Query<Row>("SELECT Timestamp, UserName, Action, EntityType, EntityId, Details FROM AuditLog ORDER BY Id DESC LIMIT @limit;", new { limit })
                .Select(r => new AuditEntry(r.Timestamp.ToDateTimeOffset(), r.UserName, r.Action, r.EntityType, r.EntityId, r.Details))
                .ToList(),
            ct);

    private sealed class Row
    {
        public string Timestamp { get; set; } = string.Empty;

        public string? UserName { get; set; }

        public string Action { get; set; } = string.Empty;

        public string EntityType { get; set; } = string.Empty;

        public string? EntityId { get; set; }

        public string? Details { get; set; }
    }
}

public sealed class AccessLogRepository(ConfigDatabase db) : IAccessLogRepository
{
    public Task AddAsync(AccessLogEntry entry, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                "INSERT INTO AccessLog (Timestamp, UserName, Success, Reason, Machine) VALUES (@Timestamp, @UserName, @Success, @Reason, @Machine);",
                new { Timestamp = entry.Timestamp.ToDb(), entry.UserName, entry.Success, entry.Reason, entry.Machine }),
            ct);

    public Task<IReadOnlyList<AccessLogEntry>> ListRecentAsync(int limit, CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<AccessLogEntry>>(
            c => c.Query<Row>("SELECT Timestamp, UserName, Success, Reason, Machine FROM AccessLog ORDER BY Id DESC LIMIT @limit;", new { limit })
                .Select(r => new AccessLogEntry(r.Timestamp.ToDateTimeOffset(), r.UserName, r.Success != 0, r.Reason, r.Machine))
                .ToList(),
            ct);

    private sealed class Row
    {
        public string Timestamp { get; set; } = string.Empty;

        public string UserName { get; set; } = string.Empty;

        public long Success { get; set; }

        public string? Reason { get; set; }

        public string? Machine { get; set; }
    }
}

public sealed class SettingsRepository(ConfigDatabase db) : ISettingsRepository
{
    public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
        db.RunAsync(c => c.ExecuteScalar<string?>("SELECT Value FROM Settings WHERE Key = @key;", new { key }), ct);

    public Task SetAsync(string key, string value, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                "INSERT INTO Settings (Key, Value) VALUES (@key, @value) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;",
                new { key, value }),
            ct);
}
