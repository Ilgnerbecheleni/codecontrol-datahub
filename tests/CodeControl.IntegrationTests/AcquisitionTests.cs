using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.IntegrationTests;

public sealed class AcquisitionTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.StopAsync();
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task Simulator_ProducesScaledGoodValues_AndStopMarksDisconnected()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var level = TestEnvironment.SimulatedVariable(device.Id, "Nível", new SimulatorSignalSettings(SimulatorSignalType.Constant, 13824, 13824));
        level.DataType = DataType.Int16;
        level.ScalingMode = ScalingMode.Linear; // 0..27648 → 0..100 %
        var created = await _env.Get<VariableService>().CreateAsync(level);
        created.IsSuccess.ShouldBeTrue(created.ErrorMessage);

        await Runtime.StartAsync();
        Runtime.State.ShouldBe(AcquisitionState.Running);

        var snapshot = await Eventually.GetAsync(
            () => Runtime.GetVariableSnapshots().Single(),
            s => s.Quality == DataQuality.Good);
        snapshot.RawValue.ShouldBe(13824);
        snapshot.Value.Number.ShouldBe(50, tolerance: 1e-9);

        var status = await Eventually.GetAsync(() => Runtime.GetDeviceStatuses().Single(), s => s.TotalReads >= 3);
        status.State.ShouldBe(DeviceConnectionState.Connected);
        status.SuccessRate.ShouldBe(100);

        await Runtime.StopAsync();
        Runtime.State.ShouldBe(AcquisitionState.Stopped);
        Runtime.GetVariableSnapshots().Single().Quality.ShouldBe(DataQuality.Disconnected);
    }

    [Fact]
    public async Task ValueWithoutUpdates_BecomesStale_AndRecoversWhenReadingResumes()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var variable = TestEnvironment.SimulatedVariable(device.Id, "Pressão");
        variable.StaleTimeoutMs = 300;
        (await _env.Get<VariableService>().CreateAsync(variable)).IsSuccess.ShouldBeTrue();

        await Runtime.StartAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(), s => s.Quality == DataQuality.Good);

        // Pausado, ninguém lê o dispositivo: o último valor envelhece e deve ser marcado STALE.
        await Runtime.PauseAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(), s => s.Quality == DataQuality.Stale);

        await Runtime.StartAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(), s => s.Quality == DataQuality.Good);
    }

    [Fact]
    public async Task Pause_StopsReading_UntilResumed()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        await _env.Get<VariableService>().CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Temperatura"));
        await Runtime.StartAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(), s => s.ReadCount >= 2);

        await Runtime.PauseAsync();
        Runtime.State.ShouldBe(AcquisitionState.Paused);
        await Task.Delay(300);
        var frozen = Runtime.GetVariableSnapshots().Single().ReadCount;
        await Task.Delay(400);
        Runtime.GetVariableSnapshots().Single().ReadCount.ShouldBe(frozen);

        await Runtime.StartAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(), s => s.ReadCount > frozen);
    }

    [Fact]
    public async Task CommunicationFailure_IsIsolatedToItsDevice()
    {
        var devices = _env.Get<DeviceService>();
        var variables = _env.Get<VariableService>();
        var healthy = (await devices.CreateAsync(TestEnvironment.SimulatedDevice("Saudável"))).Value;
        var broken = TestEnvironment.SimulatedDevice("Com falha");
        broken.ConnectionSettingsJson = CodeControl.Runtime.Simulator.SimulatorDriver.WriteSettings(new SimulatorDeviceSettings(CommunicationFailureRatePercent: 100));
        broken = (await devices.CreateAsync(broken)).Value;
        var healthyVar = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(healthy.Id, "A"))).Value;
        var brokenVar = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(broken.Id, "B"))).Value;

        await Runtime.StartAsync();

        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(s => s.VariableId == healthyVar.Id), s => s.Quality == DataQuality.Good);
        var brokenStatus = await Eventually.GetAsync(
            () => Runtime.GetDeviceStatuses().Single(s => s.DeviceId == broken.Id),
            s => s.TotalErrors > 0 && s.State is DeviceConnectionState.Reconnecting or DeviceConnectionState.Faulted);
        brokenStatus.LastError.ShouldNotBeNull().ShouldContain("simulada");
        Runtime.GetVariableSnapshots().Single(s => s.VariableId == brokenVar.Id).Quality.ShouldBe(DataQuality.Disconnected);
    }

    [Fact]
    public async Task Reload_PicksUpNewVariables_AndDisabledDevices()
    {
        var devices = _env.Get<DeviceService>();
        var variables = _env.Get<VariableService>();
        var device = (await devices.CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        await variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "A"));
        await Runtime.StartAsync();

        var added = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "B"))).Value;
        await Runtime.ReloadConfigurationAsync();
        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots().Single(s => s.VariableId == added.Id), s => s.Quality == DataQuality.Good);

        (await devices.SetEnabledAsync(device.Id, false)).IsSuccess.ShouldBeTrue();
        await Runtime.ReloadConfigurationAsync();
        Runtime.GetVariableSnapshots().ShouldAllBe(s => s.Quality == DataQuality.Disabled);
        Runtime.GetDeviceStatuses().Single().State.ShouldBe(DeviceConnectionState.Disabled);
    }
}
