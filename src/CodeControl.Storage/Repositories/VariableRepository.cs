using System.Text.Json;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Simulation;
using CodeControl.Core.Variables;
using CodeControl.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace CodeControl.Storage.Repositories;

public sealed class VariableRepository(ConfigDatabase db) : IVariableRepository
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string SelectColumns = """
        SELECT Id, DeviceId, Name, Description, GroupName, DataType, Address, Unit, Decimals, MinValue, MaxValue,
               AcquisitionIntervalMs, StorageIntervalMs, ScalingMode, Factor, Offset, RawMin, RawMax,
               EngineeringMin, EngineeringMax, Deadband, StaleTimeoutMs, Enabled, StoreHistory, AllowWrite,
               AlarmsEnabled, StorageTargets, StorageSettings, Simulation, ProtocolSettings, CreatedAt, UpdatedAt
        FROM Variables
        """;

    private const string InsertSql = """
        INSERT INTO Variables (Id, DeviceId, Name, NormalizedName, Description, GroupName, DataType, Address, Unit, Decimals,
            MinValue, MaxValue, AcquisitionIntervalMs, StorageIntervalMs, ScalingMode, Factor, Offset, RawMin, RawMax,
            EngineeringMin, EngineeringMax, Deadband, StaleTimeoutMs, Enabled, StoreHistory, AllowWrite, AlarmsEnabled,
            StorageTargets, StorageSettings, Simulation, ProtocolSettings, CreatedAt, UpdatedAt)
        VALUES (@Id, @DeviceId, @Name, @NormalizedName, @Description, @GroupName, @DataType, @Address, @Unit, @Decimals,
            @MinValue, @MaxValue, @AcquisitionIntervalMs, @StorageIntervalMs, @ScalingMode, @Factor, @Offset, @RawMin, @RawMax,
            @EngineeringMin, @EngineeringMax, @Deadband, @StaleTimeoutMs, @Enabled, @StoreHistory, @AllowWrite, @AlarmsEnabled,
            @StorageTargets, @StorageSettings, @Simulation, @ProtocolSettings, @CreatedAt, @UpdatedAt);
        """;

    public Task<IReadOnlyList<Variable>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<Variable>>(c => c.Query<VariableRow>($"{SelectColumns} ORDER BY Name COLLATE NOCASE;").Select(Map).ToList(), ct);

    public Task<IReadOnlyList<Variable>> ListByDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<Variable>>(
            c => c.Query<VariableRow>($"{SelectColumns} WHERE DeviceId = @deviceId ORDER BY Name COLLATE NOCASE;", new { deviceId = deviceId.ToDb() })
                .Select(Map).ToList(),
            ct);

    public Task<Variable?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<VariableRow>($"{SelectColumns} WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<int> CountByDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        db.RunAsync(c => (int)c.ExecuteScalar<long>("SELECT COUNT(1) FROM Variables WHERE DeviceId = @deviceId;", new { deviceId = deviceId.ToDb() }), ct);

    public Task<bool> NameExistsAsync(Guid deviceId, string name, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM Variables WHERE DeviceId = @deviceId AND NormalizedName = @name AND (@except IS NULL OR Id <> @except);",
                new { deviceId = deviceId.ToDb(), name = name.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task AddAsync(Variable variable, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute(InsertSql, ToParameters(variable)), ct);

    /// <summary>Insere várias variáveis numa única transação (tudo ou nada).</summary>
    public Task AddRangeAsync(IReadOnlyList<Variable> variables, CancellationToken ct = default) =>
        db.RunAsync(
            c =>
            {
                using SqliteTransaction tx = c.BeginTransaction();
                foreach (var variable in variables)
                {
                    c.Execute(InsertSql, ToParameters(variable), tx);
                }

                tx.Commit();
            },
            ct);

    public Task UpdateAsync(Variable variable, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE Variables SET DeviceId = @DeviceId, Name = @Name, NormalizedName = @NormalizedName, Description = @Description,
                    GroupName = @GroupName, DataType = @DataType, Address = @Address, Unit = @Unit, Decimals = @Decimals,
                    MinValue = @MinValue, MaxValue = @MaxValue, AcquisitionIntervalMs = @AcquisitionIntervalMs,
                    StorageIntervalMs = @StorageIntervalMs, ScalingMode = @ScalingMode, Factor = @Factor, Offset = @Offset,
                    RawMin = @RawMin, RawMax = @RawMax, EngineeringMin = @EngineeringMin, EngineeringMax = @EngineeringMax,
                    Deadband = @Deadband, StaleTimeoutMs = @StaleTimeoutMs, Enabled = @Enabled, StoreHistory = @StoreHistory,
                    AllowWrite = @AllowWrite, AlarmsEnabled = @AlarmsEnabled, StorageTargets = @StorageTargets, StorageSettings = @StorageSettings,
                    Simulation = @Simulation, ProtocolSettings = @ProtocolSettings, UpdatedAt = @UpdatedAt
                WHERE Id = @Id;
                """,
                ToParameters(variable)),
            ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.Execute("DELETE FROM Variables WHERE Id = @id;", new { id = id.ToDb() }), ct);

    private static object ToParameters(Variable v) => new
    {
        Id = v.Id.ToDb(),
        DeviceId = v.DeviceId.ToDb(),
        v.Name,
        NormalizedName = v.Name.ToNormalizedKey(),
        v.Description,
        GroupName = v.Group,
        DataType = v.DataType.ToString(),
        v.Address,
        v.Unit,
        v.Decimals,
        v.MinValue,
        v.MaxValue,
        v.AcquisitionIntervalMs,
        v.StorageIntervalMs,
        ScalingMode = v.ScalingMode.ToString(),
        v.Factor,
        v.Offset,
        v.RawMin,
        v.RawMax,
        v.EngineeringMin,
        v.EngineeringMax,
        v.Deadband,
        v.StaleTimeoutMs,
        v.Enabled,
        v.StoreHistory,
        v.AllowWrite,
        v.AlarmsEnabled,
        v.StorageTargets,
        StorageSettings = v.StorageSettingsJson,
        Simulation = v.Simulation is null ? null : JsonSerializer.Serialize(v.Simulation, Json),
        ProtocolSettings = v.ProtocolSettingsJson,
        CreatedAt = v.CreatedAt.ToDb(),
        UpdatedAt = v.UpdatedAt.ToDb(),
    };

    private static Variable Map(VariableRow r) => new()
    {
        Id = Guid.Parse(r.Id),
        DeviceId = Guid.Parse(r.DeviceId),
        Name = r.Name,
        Description = r.Description,
        Group = r.GroupName,
        DataType = r.DataType.ToEnum<DataType>(),
        Address = r.Address,
        Unit = r.Unit,
        Decimals = (int)r.Decimals,
        MinValue = r.MinValue,
        MaxValue = r.MaxValue,
        AcquisitionIntervalMs = (int?)r.AcquisitionIntervalMs,
        StorageIntervalMs = (int?)r.StorageIntervalMs,
        ScalingMode = r.ScalingMode.ToEnum<ScalingMode>(),
        Factor = r.Factor,
        Offset = r.Offset,
        RawMin = r.RawMin,
        RawMax = r.RawMax,
        EngineeringMin = r.EngineeringMin,
        EngineeringMax = r.EngineeringMax,
        Deadband = r.Deadband,
        StaleTimeoutMs = (int?)r.StaleTimeoutMs,
        Enabled = r.Enabled != 0,
        StoreHistory = r.StoreHistory != 0,
        AllowWrite = r.AllowWrite != 0,
        AlarmsEnabled = r.AlarmsEnabled != 0,
        StorageTargets = r.StorageTargets,
        StorageSettingsJson = r.StorageSettings,
        Simulation = r.Simulation is null ? null : JsonSerializer.Deserialize<SimulatorSignalSettings>(r.Simulation, Json),
        ProtocolSettingsJson = r.ProtocolSettings,
        CreatedAt = r.CreatedAt.ToDateTimeOffset(),
        UpdatedAt = r.UpdatedAt.ToDateTimeOffset(),
    };

    private sealed class VariableRow
    {
        public string Id { get; set; } = string.Empty;

        public string DeviceId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string? Description { get; set; }

        public string? GroupName { get; set; }

        public string DataType { get; set; } = string.Empty;

        public string? Address { get; set; }

        public string? Unit { get; set; }

        public long Decimals { get; set; }

        public double? MinValue { get; set; }

        public double? MaxValue { get; set; }

        public long? AcquisitionIntervalMs { get; set; }

        public long? StorageIntervalMs { get; set; }

        public string ScalingMode { get; set; } = string.Empty;

        public double Factor { get; set; }

        public double Offset { get; set; }

        public double RawMin { get; set; }

        public double RawMax { get; set; }

        public double EngineeringMin { get; set; }

        public double EngineeringMax { get; set; }

        public double Deadband { get; set; }

        public long? StaleTimeoutMs { get; set; }

        public long Enabled { get; set; }

        public long StoreHistory { get; set; }

        public long AllowWrite { get; set; }

        public long AlarmsEnabled { get; set; }

        public string? StorageTargets { get; set; }

        public string? StorageSettings { get; set; }

        public string? Simulation { get; set; }

        public string? ProtocolSettings { get; set; }

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;
    }
}
