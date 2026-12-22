using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Storage;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

/// <summary>
/// Cadastros de armazenamento guardados como documento JSON (coluna Definition) mais as colunas usadas em
/// consultas e índices (nome único, tipo, habilitado). Evita uma migração a cada campo novo de configuração,
/// sem perder a unicidade do nome garantida pelo banco.
/// </summary>
internal static class DefinitionJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
}

public sealed class ExternalDatabaseRepository(ConfigDatabase db) : IExternalDatabaseRepository
{
    public Task<IReadOnlyList<ExternalDatabase>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<ExternalDatabase>>(c => c.Query<Row>("SELECT Id, Definition, CreatedAt, UpdatedAt FROM ExternalDatabases ORDER BY Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<ExternalDatabase?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<Row>("SELECT Id, Definition, CreatedAt, UpdatedAt FROM ExternalDatabases WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM ExternalDatabases WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(ExternalDatabase database, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO ExternalDatabases (Id, Name, NormalizedName, Kind, Enabled, Definition, CreatedAt, UpdatedAt)
                VALUES (@Id, @Name, @NormalizedName, @Kind, @Enabled, @Definition, @CreatedAt, @UpdatedAt);
                """,
                ToParameters(database)),
            ct);

    public Task UpdateAsync(ExternalDatabase database, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE ExternalDatabases SET Name = @Name, NormalizedName = @NormalizedName, Kind = @Kind, Enabled = @Enabled,
                    Definition = @Definition, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(database)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute("DELETE FROM ExternalDatabases WHERE Id = @id;", new { id = id.ToDb() }), ct);

    private static object ToParameters(ExternalDatabase d) => new
    {
        Id = d.Id.ToDb(),
        d.Name,
        NormalizedName = d.Name.ToNormalizedKey(),
        Kind = d.Kind.ToString(),
        d.Enabled,
        Definition = JsonSerializer.Serialize(d, DefinitionJson.Options),
        CreatedAt = d.CreatedAt.ToDb(),
        UpdatedAt = d.UpdatedAt.ToDb(),
    };

    private static ExternalDatabase Map(Row r)
    {
        var d = JsonSerializer.Deserialize<ExternalDatabase>(r.Definition, DefinitionJson.Options)
                ?? throw new InvalidDataException($"Cadastro do banco externo {r.Id} vazio.");
        d.CreatedAt = r.CreatedAt.ToDateTimeOffset();
        d.UpdatedAt = r.UpdatedAt.ToDateTimeOffset();
        return d.Id == Guid.Parse(r.Id) ? d : throw new InvalidDataException($"Cadastro do banco externo {r.Id} inconsistente.");
    }

    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Definition { get; set; } = string.Empty;

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}

public sealed class StorageTableRepository(ConfigDatabase db) : IStorageTableRepository
{
    public Task<IReadOnlyList<StorageTable>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<StorageTable>>(c => c.Query<Row>("SELECT Id, Definition, CreatedAt, UpdatedAt FROM StorageTables ORDER BY Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<StorageTable?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<Row>("SELECT Id, Definition, CreatedAt, UpdatedAt FROM StorageTables WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM StorageTables WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(StorageTable table, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO StorageTables (Id, Name, NormalizedName, DestinationId, Enabled, Definition, CreatedAt, UpdatedAt)
                VALUES (@Id, @Name, @NormalizedName, @DestinationId, @Enabled, @Definition, @CreatedAt, @UpdatedAt);
                """,
                ToParameters(table)),
            ct);

    public Task UpdateAsync(StorageTable table, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE StorageTables SET Name = @Name, NormalizedName = @NormalizedName, DestinationId = @DestinationId,
                    Enabled = @Enabled, Definition = @Definition, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(table)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute("DELETE FROM StorageTables WHERE Id = @id;", new { id = id.ToDb() }), ct);

    private static object ToParameters(StorageTable t) => new
    {
        Id = t.Id.ToDb(),
        t.Name,
        NormalizedName = t.Name.ToNormalizedKey(),
        DestinationId = t.DestinationId?.ToDb(),
        t.Enabled,
        Definition = JsonSerializer.Serialize(t, DefinitionJson.Options),
        CreatedAt = t.CreatedAt.ToDb(),
        UpdatedAt = t.UpdatedAt.ToDb(),
    };

    private static StorageTable Map(Row r)
    {
        var t = JsonSerializer.Deserialize<StorageTable>(r.Definition, DefinitionJson.Options)
                ?? throw new InvalidDataException($"Cadastro da tabela {r.Id} vazio.");
        t.CreatedAt = r.CreatedAt.ToDateTimeOffset();
        t.UpdatedAt = r.UpdatedAt.ToDateTimeOffset();
        return t.Id == Guid.Parse(r.Id) ? t : throw new InvalidDataException($"Cadastro da tabela {r.Id} inconsistente.");
    }

    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Definition { get; set; } = string.Empty;

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}

public sealed class SchemaChangeRepository(ConfigDatabase db) : ISchemaChangeRepository
{
    public Task AddAsync(SchemaChange change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        return db.RunAsync(
            c => c.Execute(
                "INSERT INTO SchemaChanges (Timestamp, Target, TableName, Statements, UserName) VALUES (@Timestamp, @Target, @TableName, @Statements, @UserName);",
                new { Timestamp = change.Timestamp.ToDb(), change.Target, change.TableName, change.Statements, change.UserName }),
            ct);
    }

    public Task<IReadOnlyList<SchemaChange>> ListRecentAsync(int limit, CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<SchemaChange>>(
            c => c.Query<Row>(
                    "SELECT Timestamp, Target, TableName, Statements, UserName FROM SchemaChanges ORDER BY Id DESC LIMIT @limit;",
                    new { limit })
                .Select(r => new SchemaChange(r.Timestamp.ToDateTimeOffset(), r.Target, r.TableName, r.Statements, r.UserName))
                .ToList(),
            ct);

    private sealed class Row
    {
        public string Timestamp { get; set; } = string.Empty;

        public string Target { get; set; } = string.Empty;

        public string TableName { get; set; } = string.Empty;

        public string Statements { get; set; } = string.Empty;

        public string? UserName { get; set; }
    }
}
