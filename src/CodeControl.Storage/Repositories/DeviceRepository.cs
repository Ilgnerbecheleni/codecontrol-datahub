using CodeControl.Core.Abstractions;
using CodeControl.Core.Devices;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

public sealed class DeviceRepository(ConfigDatabase db) : IDeviceRepository
{
    private const string SelectColumns = """
        SELECT Id, Name, Description, Manufacturer, Model, Location, GroupName, Protocol, ConnectionSettings,
               PollingIntervalMs, TimeoutMs, RetryCount, ReconnectIntervalMs, Enabled, CreatedAt, UpdatedAt
        FROM Devices
        """;

    public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<Device>>(
            c => c.Query<DeviceRow>($"{SelectColumns} ORDER BY GroupName, Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<Device?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<DeviceRow>($"{SelectColumns} WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM Devices WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(Device device, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO Devices (Id, Name, NormalizedName, Description, Manufacturer, Model, Location, GroupName, Protocol,
                    ConnectionSettings, PollingIntervalMs, TimeoutMs, RetryCount, ReconnectIntervalMs, Enabled, CreatedAt, UpdatedAt)
                VALUES (@Id, @Name, @NormalizedName, @Description, @Manufacturer, @Model, @Location, @GroupName, @Protocol,
                    @ConnectionSettings, @PollingIntervalMs, @TimeoutMs, @RetryCount, @ReconnectIntervalMs, @Enabled, @CreatedAt, @UpdatedAt);
                """,
                ToParameters(device)),
            ct);

    public Task UpdateAsync(Device device, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE Devices SET Name = @Name, NormalizedName = @NormalizedName, Description = @Description,
                    Manufacturer = @Manufacturer, Model = @Model, Location = @Location, GroupName = @GroupName,
                    Protocol = @Protocol, ConnectionSettings = @ConnectionSettings, PollingIntervalMs = @PollingIntervalMs,
                    TimeoutMs = @TimeoutMs, RetryCount = @RetryCount, ReconnectIntervalMs = @ReconnectIntervalMs,
                    Enabled = @Enabled, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(device)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(
            c =>
            {
                using var tx = c.BeginTransaction();
                c.Execute("DELETE FROM Variables WHERE DeviceId = @id;", new { id = id.ToDb() }, tx);
                c.Execute("DELETE FROM Devices WHERE Id = @id;", new { id = id.ToDb() }, tx);
                tx.Commit();
            },
            ct);

    private static object ToParameters(Device d) => new
    {
        Id = d.Id.ToDb(),
        d.Name,
        NormalizedName = d.Name.ToNormalizedKey(),
        d.Description,
        d.Manufacturer,
        d.Model,
        d.Location,
        GroupName = d.Group,
        Protocol = d.Protocol.ToString(),
        ConnectionSettings = d.ConnectionSettingsJson,
        d.PollingIntervalMs,
        d.TimeoutMs,
        d.RetryCount,
        d.ReconnectIntervalMs,
        d.Enabled,
        CreatedAt = d.CreatedAt.ToDb(),
        UpdatedAt = d.UpdatedAt.ToDb(),
    };

    private static Device Map(DeviceRow r) => new()
    {
        Id = Guid.Parse(r.Id),
        Name = r.Name,
        Description = r.Description,
        Manufacturer = r.Manufacturer,
        Model = r.Model,
        Location = r.Location,
        Group = r.GroupName,
        Protocol = r.Protocol.ToEnum<ProtocolType>(),
        ConnectionSettingsJson = r.ConnectionSettings,
        PollingIntervalMs = (int)r.PollingIntervalMs,
        TimeoutMs = (int)r.TimeoutMs,
        RetryCount = (int)r.RetryCount,
        ReconnectIntervalMs = (int)r.ReconnectIntervalMs,
        Enabled = r.Enabled != 0,
        CreatedAt = r.CreatedAt.ToDateTimeOffset(),
        UpdatedAt = r.UpdatedAt.ToDateTimeOffset(),
    };

    /// <summary>Linha como vem do SQLite (INTEGER = long, TEXT = string). Mapeada à mão para a entidade.</summary>
    private sealed class DeviceRow
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string? Description { get; set; }

        public string? Manufacturer { get; set; }

        public string? Model { get; set; }

        public string? Location { get; set; }

        public string? GroupName { get; set; }

        public string Protocol { get; set; } = string.Empty;

        public string? ConnectionSettings { get; set; }

        public long PollingIntervalMs { get; set; }

        public long TimeoutMs { get; set; }

        public long RetryCount { get; set; }

        public long ReconnectIntervalMs { get; set; }

        public long Enabled { get; set; }

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}
