using System.Text.Json;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Dashboards;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

/// <summary>Dashboards como documento JSON (layout e componentes) mais nome único e ordem em colunas próprias.</summary>
public sealed class DashboardRepository(ConfigDatabase db) : IDashboardRepository
{
    public Task<IReadOnlyList<Dashboard>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<Dashboard>>(c => c.Query<Row>("SELECT Id, Definition, CreatedAt, UpdatedAt FROM Dashboards ORDER BY SortOrder, Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<Dashboard?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<Row>("SELECT Id, Definition, CreatedAt, UpdatedAt FROM Dashboards WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM Dashboards WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(Dashboard dashboard, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO Dashboards (Id, Name, NormalizedName, SortOrder, Definition, CreatedAt, UpdatedAt)
                VALUES (@Id, @Name, @NormalizedName, @SortOrder, @Definition, @CreatedAt, @UpdatedAt);
                """,
                ToParameters(dashboard)),
            ct);

    public Task UpdateAsync(Dashboard dashboard, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE Dashboards SET Name = @Name, NormalizedName = @NormalizedName, SortOrder = @SortOrder, Definition = @Definition, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(dashboard)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute("DELETE FROM Dashboards WHERE Id = @id;", new { id = id.ToDb() }), ct);

    private static object ToParameters(Dashboard d) => new
    {
        Id = d.Id.ToDb(),
        d.Name,
        NormalizedName = d.Name.ToNormalizedKey(),
        d.SortOrder,
        Definition = JsonSerializer.Serialize(d, DefinitionJson.Options),
        CreatedAt = d.CreatedAt.ToDb(),
        UpdatedAt = d.UpdatedAt.ToDb(),
    };

    private static Dashboard Map(Row r)
    {
        var d = JsonSerializer.Deserialize<Dashboard>(r.Definition, DefinitionJson.Options)
                ?? throw new InvalidDataException($"Dashboard {r.Id} vazio.");
        d.CreatedAt = r.CreatedAt.ToDateTimeOffset();
        d.UpdatedAt = r.UpdatedAt.ToDateTimeOffset();
        return d.Id == Guid.Parse(r.Id) ? d : throw new InvalidDataException($"Dashboard {r.Id} inconsistente.");
    }

    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Definition { get; set; } = string.Empty;

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}
