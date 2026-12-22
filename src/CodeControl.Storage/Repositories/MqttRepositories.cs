using System.Text.Json;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Mqtt;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

public sealed class MqttConnectionRepository(ConfigDatabase db) : IMqttConnectionRepository
{
    private const string Columns = """
        Id, Name, Host, Port, ClientId, UserName, ProtectedPassword, UseTls, CaCertificatePath, ClientCertificatePath,
        ProtectedClientCertificatePassword, AllowUntrustedCertificate, KeepAliveSeconds, CleanSession, Qos, AutoReconnect,
        ProtocolVersion, Enabled, CreatedAt, UpdatedAt
        """;

    public Task<IReadOnlyList<MqttConnection>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<MqttConnection>>(c => c.Query<Row>($"SELECT {Columns} FROM MqttConnections ORDER BY Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<MqttConnection?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<Row>($"SELECT {Columns} FROM MqttConnections WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM MqttConnections WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(MqttConnection connection, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO MqttConnections (Id, Name, NormalizedName, Host, Port, ClientId, UserName, ProtectedPassword, UseTls,
                    CaCertificatePath, ClientCertificatePath, ProtectedClientCertificatePassword, AllowUntrustedCertificate,
                    KeepAliveSeconds, CleanSession, Qos, AutoReconnect, ProtocolVersion, Enabled, CreatedAt, UpdatedAt)
                VALUES (@Id, @Name, @NormalizedName, @Host, @Port, @ClientId, @UserName, @ProtectedPassword, @UseTls,
                    @CaCertificatePath, @ClientCertificatePath, @ProtectedClientCertificatePassword, @AllowUntrustedCertificate,
                    @KeepAliveSeconds, @CleanSession, @Qos, @AutoReconnect, @ProtocolVersion, @Enabled, @CreatedAt, @UpdatedAt);
                """,
                ToParameters(connection)),
            ct);

    public Task UpdateAsync(MqttConnection connection, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE MqttConnections SET Name = @Name, NormalizedName = @NormalizedName, Host = @Host, Port = @Port,
                    ClientId = @ClientId, UserName = @UserName, ProtectedPassword = @ProtectedPassword, UseTls = @UseTls,
                    CaCertificatePath = @CaCertificatePath, ClientCertificatePath = @ClientCertificatePath,
                    ProtectedClientCertificatePassword = @ProtectedClientCertificatePassword,
                    AllowUntrustedCertificate = @AllowUntrustedCertificate, KeepAliveSeconds = @KeepAliveSeconds,
                    CleanSession = @CleanSession, Qos = @Qos, AutoReconnect = @AutoReconnect, ProtocolVersion = @ProtocolVersion,
                    Enabled = @Enabled, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(connection)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute("DELETE FROM MqttConnections WHERE Id = @id;", new { id = id.ToDb() }), ct);

    private static object ToParameters(MqttConnection m) => new
    {
        Id = m.Id.ToDb(),
        m.Name,
        NormalizedName = m.Name.ToNormalizedKey(),
        m.Host,
        m.Port,
        m.ClientId,
        m.UserName,
        m.ProtectedPassword,
        m.UseTls,
        m.CaCertificatePath,
        m.ClientCertificatePath,
        m.ProtectedClientCertificatePassword,
        m.AllowUntrustedCertificate,
        m.KeepAliveSeconds,
        m.CleanSession,
        m.Qos,
        m.AutoReconnect,
        ProtocolVersion = m.ProtocolVersion.ToString(),
        m.Enabled,
        CreatedAt = m.CreatedAt.ToDb(),
        UpdatedAt = m.UpdatedAt.ToDb(),
    };

    private static MqttConnection Map(Row r) => new()
    {
        Id = Guid.Parse(r.Id),
        Name = r.Name,
        Host = r.Host,
        Port = (int)r.Port,
        ClientId = r.ClientId,
        UserName = r.UserName,
        ProtectedPassword = r.ProtectedPassword,
        UseTls = r.UseTls != 0,
        CaCertificatePath = r.CaCertificatePath,
        ClientCertificatePath = r.ClientCertificatePath,
        ProtectedClientCertificatePassword = r.ProtectedClientCertificatePassword,
        AllowUntrustedCertificate = r.AllowUntrustedCertificate != 0,
        KeepAliveSeconds = (int)r.KeepAliveSeconds,
        CleanSession = r.CleanSession != 0,
        Qos = (int)r.Qos,
        AutoReconnect = r.AutoReconnect != 0,
        ProtocolVersion = r.ProtocolVersion.ToEnum<MqttProtocolVersion>(),
        Enabled = r.Enabled != 0,
        CreatedAt = r.CreatedAt.ToDateTimeOffset(),
        UpdatedAt = r.UpdatedAt.ToDateTimeOffset(),
    };

    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Host { get; set; } = string.Empty;

        public long Port { get; set; }

        public string? ClientId { get; set; }

        public string? UserName { get; set; }

        public string? ProtectedPassword { get; set; }

        public long UseTls { get; set; }

        public string? CaCertificatePath { get; set; }

        public string? ClientCertificatePath { get; set; }

        public string? ProtectedClientCertificatePassword { get; set; }

        public long AllowUntrustedCertificate { get; set; }

        public long KeepAliveSeconds { get; set; }

        public long CleanSession { get; set; }

        public long Qos { get; set; }

        public long AutoReconnect { get; set; }

        public string ProtocolVersion { get; set; } = string.Empty;

        public long Enabled { get; set; }

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}

public sealed class MqttPublicationRepository(ConfigDatabase db) : IMqttPublicationRepository
{
    private const string Columns = """
        Id, Name, ConnectionId, VariableIds, TopicTemplate, Qos, Retain, TriggerMode, IntervalMs, Format, Template,
        PublishBadQuality, BufferOffline, Enabled, CreatedAt, UpdatedAt
        """;

    public Task<IReadOnlyList<MqttPublication>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<MqttPublication>>(c => c.Query<Row>($"SELECT {Columns} FROM MqttPublications ORDER BY Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<MqttPublication?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<Row>($"SELECT {Columns} FROM MqttPublications WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM MqttPublications WHERE NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(MqttPublication publication, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO MqttPublications (Id, Name, NormalizedName, ConnectionId, VariableIds, TopicTemplate, Qos, Retain,
                    TriggerMode, IntervalMs, Format, Template, PublishBadQuality, BufferOffline, Enabled, CreatedAt, UpdatedAt)
                VALUES (@Id, @Name, @NormalizedName, @ConnectionId, @VariableIds, @TopicTemplate, @Qos, @Retain,
                    @TriggerMode, @IntervalMs, @Format, @Template, @PublishBadQuality, @BufferOffline, @Enabled, @CreatedAt, @UpdatedAt);
                """,
                ToParameters(publication)),
            ct);

    public Task UpdateAsync(MqttPublication publication, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE MqttPublications SET Name = @Name, NormalizedName = @NormalizedName, ConnectionId = @ConnectionId,
                    VariableIds = @VariableIds, TopicTemplate = @TopicTemplate, Qos = @Qos, Retain = @Retain,
                    TriggerMode = @TriggerMode, IntervalMs = @IntervalMs, Format = @Format, Template = @Template,
                    PublishBadQuality = @PublishBadQuality, BufferOffline = @BufferOffline, Enabled = @Enabled, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(publication)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute("DELETE FROM MqttPublications WHERE Id = @id;", new { id = id.ToDb() }), ct);

    private static object ToParameters(MqttPublication p) => new
    {
        Id = p.Id.ToDb(),
        p.Name,
        NormalizedName = p.Name.ToNormalizedKey(),
        ConnectionId = p.ConnectionId?.ToDb(),
        VariableIds = JsonSerializer.Serialize(p.VariableIds),
        p.TopicTemplate,
        p.Qos,
        p.Retain,
        TriggerMode = p.Trigger.ToString(),
        p.IntervalMs,
        Format = p.Format.ToString(),
        p.Template,
        p.PublishBadQuality,
        p.BufferOffline,
        p.Enabled,
        CreatedAt = p.CreatedAt.ToDb(),
        UpdatedAt = p.UpdatedAt.ToDb(),
    };

    private static MqttPublication Map(Row r) => new()
    {
        Id = Guid.Parse(r.Id),
        Name = r.Name,
        ConnectionId = r.ConnectionId is null ? null : Guid.Parse(r.ConnectionId),
        VariableIds = JsonSerializer.Deserialize<List<Guid>>(r.VariableIds) ?? [],
        TopicTemplate = r.TopicTemplate,
        Qos = (int)r.Qos,
        Retain = r.Retain != 0,
        Trigger = r.TriggerMode.ToEnum<PublicationTrigger>(),
        IntervalMs = (int)r.IntervalMs,
        Format = r.Format.ToEnum<PublicationPayloadFormat>(),
        Template = r.Template,
        PublishBadQuality = r.PublishBadQuality != 0,
        BufferOffline = r.BufferOffline != 0,
        Enabled = r.Enabled != 0,
        CreatedAt = r.CreatedAt.ToDateTimeOffset(),
        UpdatedAt = r.UpdatedAt.ToDateTimeOffset(),
    };

    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string? ConnectionId { get; set; }

        public string VariableIds { get; set; } = "[]";

        public string TopicTemplate { get; set; } = string.Empty;

        public long Qos { get; set; }

        public long Retain { get; set; }

        public string TriggerMode { get; set; } = string.Empty;

        public long IntervalMs { get; set; }

        public string Format { get; set; } = string.Empty;

        public string? Template { get; set; }

        public long PublishBadQuality { get; set; }

        public long BufferOffline { get; set; }

        public long Enabled { get; set; }

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}
