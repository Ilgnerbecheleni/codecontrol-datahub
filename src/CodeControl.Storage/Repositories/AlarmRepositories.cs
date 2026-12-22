using CodeControl.Core.Users;
using System.Text.Json;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

/// <summary>
/// Cadastro guardado como documento JSON com nome único em coluna própria (mesmo formato dos dashboards).
/// Campos novos no modelo não exigem migração; o nome continua com unicidade garantida pelo banco.
/// </summary>
public abstract class JsonDocumentRepository<T>(ConfigDatabase db, string table)
    where T : class
{
    public Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<T>>(c => c.Query<Row>($"SELECT Id, Definition, CreatedAt, UpdatedAt FROM {table} ORDER BY Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<T?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<Row>($"SELECT Id, Definition, CreatedAt, UpdatedAt FROM {table} WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                $"SELECT COUNT(1) FROM {table} WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(T item, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute($"INSERT INTO {table} (Id, Name, NormalizedName, Definition, CreatedAt, UpdatedAt) VALUES (@Id, @Name, @NormalizedName, @Definition, @CreatedAt, @UpdatedAt);", Parameters(item)), ct);

    public Task UpdateAsync(T item, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute($"UPDATE {table} SET Name = @Name, NormalizedName = @NormalizedName, Definition = @Definition, UpdatedAt = @UpdatedAt WHERE Id = @Id;", Parameters(item)), ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute($"DELETE FROM {table} WHERE Id = @id;", new { id = id.ToDb() }), ct);

    protected abstract (Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt) Keys(T item);

    protected abstract void SetTimestamps(T item, DateTimeOffset createdAt, DateTimeOffset updatedAt);

    private object Parameters(T item)
    {
        var (id, name, created, updated) = Keys(item);
        return new
        {
            Id = id.ToDb(),
            Name = name,
            NormalizedName = name.ToNormalizedKey(),
            Definition = JsonSerializer.Serialize(item, DefinitionJson.Options),
            CreatedAt = created.ToDb(),
            UpdatedAt = updated.ToDb(),
        };
    }

    private T Map(Row r)
    {
        var item = JsonSerializer.Deserialize<T>(r.Definition, DefinitionJson.Options) ?? throw new InvalidDataException($"{table} {r.Id} vazio.");
        SetTimestamps(item, r.CreatedAt.ToDateTimeOffset(), r.UpdatedAt.ToDateTimeOffset());
        return Keys(item).Id == Guid.Parse(r.Id) ? item : throw new InvalidDataException($"{table} {r.Id} inconsistente.");
    }

    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Definition { get; set; } = string.Empty;

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}

public sealed class AlarmRepository(ConfigDatabase db) : JsonDocumentRepository<AlarmDefinition>(db, "Alarms"), IAlarmRepository
{
    protected override (Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt) Keys(AlarmDefinition item) => (item.Id, item.Name, item.CreatedAt, item.UpdatedAt);

    protected override void SetTimestamps(AlarmDefinition item, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        item.CreatedAt = createdAt;
        item.UpdatedAt = updatedAt;
    }
}

public sealed class NotificationGroupRepository(ConfigDatabase db) : JsonDocumentRepository<NotificationGroup>(db, "NotificationGroups"), INotificationGroupRepository
{
    protected override (Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt) Keys(NotificationGroup item) => (item.Id, item.Name, item.CreatedAt, item.UpdatedAt);

    protected override void SetTimestamps(NotificationGroup item, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        item.CreatedAt = createdAt;
        item.UpdatedAt = updatedAt;
    }
}

public sealed class UserGroupRepository(ConfigDatabase db) : JsonDocumentRepository<UserGroup>(db, "UserGroups"), IUserGroupRepository
{
    protected override (Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt) Keys(UserGroup item) => (item.Id, item.Name, item.CreatedAt, item.UpdatedAt);

    protected override void SetTimestamps(UserGroup item, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        item.CreatedAt = createdAt;
        item.UpdatedAt = updatedAt;
    }
}

public sealed class ReportRepository(ConfigDatabase db) : JsonDocumentRepository<Core.Reports.ReportDefinition>(db, "Reports"), IReportRepository
{
    protected override (Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt) Keys(Core.Reports.ReportDefinition item) => (item.Id, item.Name, item.CreatedAt, item.UpdatedAt);

    protected override void SetTimestamps(Core.Reports.ReportDefinition item, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        item.CreatedAt = createdAt;
        item.UpdatedAt = updatedAt;
    }
}
