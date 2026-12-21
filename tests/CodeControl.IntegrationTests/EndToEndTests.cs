using CodeControl.Application.Devices;
using CodeControl.Application.Security;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Values;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Os 10 fluxos da primeira entrega, sem a camada visual: criar administrador, login, cadastrar
/// dispositivo simulado e variáveis, editar e excluir, adquirir, "fechar" e "reabrir" o aplicativo.
/// </summary>
public sealed class EndToEndTests
{
    [Fact]
    public async Task FirstDeliveryFlow_SurvivesRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "ccdh-tests", Guid.NewGuid().ToString("N"));
        Guid deviceId;
        try
        {
            await using (var first = TestEnvironment.Create(root))
            {
                var auth = first.Get<AuthService>();
                (await auth.IsSetupRequiredAsync()).ShouldBeTrue();
                (await auth.CreateInitialAdministratorAsync(new InitialAdminRequest("admin", "Administrador", "Industria2026", "Industria2026"))).IsSuccess.ShouldBeTrue();
                await auth.LogoutAsync();
                (await auth.LoginAsync("admin", "Industria2026")).IsSuccess.ShouldBeTrue();

                var device = (await first.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice("ESP32 Reservatório"))).Value;
                deviceId = device.Id;
                var variables = first.Get<VariableService>();
                var nivel = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Nível"))).Value;
                var vazao = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Vazão"))).Value;
                var temp = (await variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Temp"))).Value;

                nivel.Unit = "%";
                (await variables.UpdateAsync(nivel)).IsSuccess.ShouldBeTrue();
                (await variables.DeleteAsync(temp.Id)).IsSuccess.ShouldBeTrue();

                var runtime = first.Get<IRuntimeClient>();
                await runtime.StartAsync();
                await Eventually.GetAsync(() => runtime.GetVariableSnapshots(), s => s.Count == 2 && s.All(v => v.Quality == DataQuality.Good));
                await runtime.StopAsync();
                _ = vazao;
            }

            await using var reopened = TestEnvironment.Create(root);
            var auth2 = reopened.Get<AuthService>();
            (await auth2.IsSetupRequiredAsync()).ShouldBeFalse();
            (await auth2.LoginAsync("admin", "Industria2026")).IsSuccess.ShouldBeTrue();

            var devices = await reopened.Get<DeviceService>().ListAsync();
            devices.Single().Id.ShouldBe(deviceId);
            var vars = await reopened.Get<VariableService>().ListByDeviceAsync(deviceId);
            vars.Select(v => v.Name).ShouldBe(["Nível", "Vazão"]);
            vars.Single(v => v.Name == "Nível").Unit.ShouldBe("%");
        }
        finally
        {
            TestEnvironment.DeleteDirectory(root);
        }
    }
}
