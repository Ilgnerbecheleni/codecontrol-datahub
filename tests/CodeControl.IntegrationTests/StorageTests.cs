using CodeControl.Core.Abstractions;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Variables;
using CodeControl.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace CodeControl.IntegrationTests;

public sealed class StorageTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;

    public ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public void Migrate_IsIdempotent_AndDatabaseIsHealthy()
    {
        var migrator = _env.Get<ConfigDatabaseMigrator>();
        migrator.Migrate().ShouldBe(ConfigDatabaseMigrator.LatestVersion);
        migrator.Migrate().ShouldBe(ConfigDatabaseMigrator.LatestVersion);
        migrator.CheckIntegrity().ShouldBeTrue();
    }

    [Fact]
    public async Task Device_And_Variable_RoundTripAllFields()
    {
        var devices = _env.Get<IDeviceRepository>();
        var variables = _env.Get<IVariableRepository>();
        var now = DateTimeOffset.UtcNow;
        var device = new Device
        {
            Name = "Compressor 01", Description = "Linha 2", Manufacturer = "ACME", Model = "X1", Location = "Galpão A",
            Group = "Utilidades", Protocol = ProtocolType.Simulator, ConnectionSettingsJson = """{"communicationFailureRatePercent":5}""",
            PollingIntervalMs = 250, TimeoutMs = 1500, RetryCount = 4, ReconnectIntervalMs = 2000, Enabled = false,
            CreatedAt = now, UpdatedAt = now,
        };
        await devices.AddAsync(device);

        var variable = new Variable
        {
            DeviceId = device.Id, Name = "Pressão", Description = "Saída", Group = "Ar", DataType = DataType.UInt16, Address = "sim:1",
            Unit = "bar", Decimals = 3, MinValue = 0, MaxValue = 12, AcquisitionIntervalMs = 500, StorageIntervalMs = 5000,
            ScalingMode = ScalingMode.Linear, RawMin = 0, RawMax = 27648, EngineeringMin = 0, EngineeringMax = 12, Deadband = 0.1,
            StaleTimeoutMs = 3000, StoreHistory = true, AlarmsEnabled = true, StorageTargets = "local",
            Simulation = new SimulatorSignalSettings(SimulatorSignalType.Ramp, 0, 27648, 60, 1.5), CreatedAt = now, UpdatedAt = now,
        };
        await variables.AddAsync(variable);

        var loadedDevice = (await devices.GetAsync(device.Id))!;
        loadedDevice.ShouldBeEquivalentTo(device);

        var loaded = (await variables.GetAsync(variable.Id))!;
        loaded.Name.ShouldBe("Pressão");
        loaded.DataType.ShouldBe(DataType.UInt16);
        loaded.ScalingMode.ShouldBe(ScalingMode.Linear);
        loaded.EngineeringMax.ShouldBe(12);
        loaded.AcquisitionIntervalMs.ShouldBe(500);
        loaded.MinValue.ShouldBe(0);
        loaded.Simulation.ShouldBe(variable.Simulation);
        loaded.CreatedAt.ShouldBe(variable.CreatedAt);
    }

    [Fact]
    public async Task VariableNames_AreUniquePerDevice_IgnoringCase()
    {
        var devices = _env.Get<IDeviceRepository>();
        var variables = _env.Get<IVariableRepository>();
        var a = TestEnvironment.SimulatedDevice("A");
        var b = TestEnvironment.SimulatedDevice("B");
        await devices.AddAsync(a);
        await devices.AddAsync(b);
        await variables.AddAsync(TestEnvironment.SimulatedVariable(a.Id, "Temperatura"));
        await variables.AddAsync(TestEnvironment.SimulatedVariable(b.Id, "Temperatura")); // outro dispositivo: permitido

        (await variables.NameExistsAsync(a.Id, "TEMPERATURA", null)).ShouldBeTrue();
        await Should.ThrowAsync<SqliteException>(() => variables.AddAsync(TestEnvironment.SimulatedVariable(a.Id, "temperatura")));
    }

    [Fact]
    public async Task DeleteDevice_RemovesItsVariables()
    {
        var devices = _env.Get<IDeviceRepository>();
        var variables = _env.Get<IVariableRepository>();
        var device = TestEnvironment.SimulatedDevice();
        await devices.AddAsync(device);
        await variables.AddRangeAsync([TestEnvironment.SimulatedVariable(device.Id, "A"), TestEnvironment.SimulatedVariable(device.Id, "B")]);

        await devices.DeleteAsync(device.Id);

        (await devices.GetAsync(device.Id)).ShouldBeNull();
        (await variables.CountByDeviceAsync(device.Id)).ShouldBe(0);
    }
}
