using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using Shouldly;

namespace CodeControl.IntegrationTests;

public sealed class CalculatedVariableTests
{
    private static Device CalculatedDevice() => new()
    {
        Name = "Cálculos",
        Protocol = ProtocolType.Calculated,
        PollingIntervalMs = 100,
        ReconnectIntervalMs = 500,
        TimeoutMs = 1000,
    };

    private static Variable Calc(Guid deviceId, string name, string expression, DataType type = DataType.Float64) => new()
    {
        DeviceId = deviceId,
        Name = name,
        DataType = type,
        Address = expression,
    };

    [Fact]
    public async Task Engine_EvaluatesExpressions_InDependencyOrder_WithQualityAndValidation()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var devices = env.Get<DeviceService>();
        var variables = env.Get<VariableService>();

        var meter = (await devices.CreateAsync(TestEnvironment.SimulatedDevice("Medidor"))).Value;
        var tensao = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(meter.Id, "Tensão", new SimulatorSignalSettings(SimulatorSignalType.Constant, 220, 220, 1)))).Value;
        await variables.CreateAsync(TestEnvironment.SimulatedVariable(meter.Id, "Corrente", new SimulatorSignalSettings(SimulatorSignalType.Constant, 50, 50, 1)));

        var calc = (await devices.CreateAsync(CalculatedDevice())).Value;
        // Criada antes da variável de que depende: a ordem de cálculo vem das referências, não do cadastro.
        var kw = await variables.CreateAsync(Calc(calc.Id, "Potência kW", "[Potência W] / 1000"));
        kw.IsFailure.ShouldBeTrue("[Potência W] ainda não existe");
        var watts = (await variables.CreateAsync(Calc(calc.Id, "Potência W", "[Tensão] * [Corrente]"))).Value;
        var kilowatts = (await variables.CreateAsync(Calc(calc.Id, "Potência kW", "[Potência W] / 1000"))).Value;
        var alto = (await variables.CreateAsync(Calc(calc.Id, "Consumo alto", "[Potência kW] > 10", DataType.Boolean))).Value;

        // Ciclo, auto-referência, sintaxe e escrita são recusados.
        watts.Address = "[Potência kW] * 1000";
        var cycle = await variables.UpdateAsync(watts);
        cycle.IsFailure.ShouldBeTrue();
        cycle.ErrorMessage!.ShouldContain("circular");
        (await variables.CreateAsync(Calc(calc.Id, "Erro", "[Tensão] *"))).IsFailure.ShouldBeTrue();
        var writable = Calc(calc.Id, "Escrita", "[Tensão]");
        writable.AllowWrite = true;
        (await variables.CreateAsync(writable)).IsFailure.ShouldBeTrue();

        // Excluir ou renomear o que uma expressão usa é bloqueado.
        (await variables.DeleteAsync(tensao.Id)).ErrorMessage!.ShouldContain("Potência W");
        tensao.Name = "Tensão L1";
        (await variables.UpdateAsync(tensao)).IsFailure.ShouldBeTrue();
        (await devices.DeleteAsync(meter.Id)).IsFailure.ShouldBeTrue();

        var runtime = env.Get<IRuntimeClient>();
        await runtime.StartAsync();
        var snapshots = await Eventually.GetAsync(
            () => runtime.GetVariableSnapshots(),
            s => s.Where(v => v.DeviceId == calc.Id).Count(v => v.Quality == DataQuality.Good) == 3,
            timeoutMs: 8000,
            describe: s => string.Join(", ", s.Select(v => $"{v.VariableId}:{v.Quality}:{v.Value}")));
        snapshots.Single(s => s.VariableId == watts.Id).Value.Number.ShouldBe(11000, 0.01);
        snapshots.Single(s => s.VariableId == kilowatts.Id).Value.Number.ShouldBe(11, 0.001);
        snapshots.Single(s => s.VariableId == alto.Id).Value.Boolean.ShouldBeTrue();

        // Sem a entrada (dispositivo desabilitado), o cálculo fica sem valor bom em vez de inventar um.
        (await devices.SetEnabledAsync(meter.Id, false)).IsSuccess.ShouldBeTrue();
        await runtime.ReloadConfigurationAsync();
        await Eventually.GetAsync(
            () => runtime.GetVariableSnapshots().Single(s => s.VariableId == watts.Id),
            s => s.Quality != DataQuality.Good,
            timeoutMs: 8000);
        await runtime.StopAsync();
    }
}
