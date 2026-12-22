using System.Globalization;
using System.Security.Cryptography;
using CodeControl.Application.Devices;
using CodeControl.Application.Reports;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Licensing;
using CodeControl.Core.Reports;
using CodeControl.Core.Users;
using CodeControl.Infrastructure.Licensing;
using CodeControl.Reporting;
using CodeControl.Runtime.Engine;
using CodeControl.Runtime.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeControl.IntegrationTests;

/// <summary>Licenciamento (etapa 9): avaliação, FREE, ativação assinada e limites no motor sem apagar nada.</summary>
public sealed class LicenseTests : IAsyncLifetime
{
    private const string Machine = "ABCD-EFGH-JKLM-NPQR";
    private readonly ECDsa _issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private TestEnvironment _env = null!;

    private LicenseService Licenses => _env.Get<LicenseService>();

    public async ValueTask InitializeAsync()
    {
        var publicKey = Convert.ToBase64String(_issuer.ExportSubjectPublicKeyInfo());
        _env = TestEnvironment.Create(configure: s =>
        {
            s.AddSingleton(new LicenseOptions { PublicKey = publicKey, MachineCode = () => Machine });
            s.AddReporting(new ReportOptions { Directory = Path.Combine(Path.GetTempPath(), "ccdh-tests", "reports-" + Guid.NewGuid().ToString("N")) });
        });
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _issuer.Dispose();
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private string Issue(LicenseEdition edition, string machine = Machine, DateTimeOffset? expires = null, int? maxVariables = null) =>
        LicenseCodec.Encode(new LicenseDocument
        {
            LicenseId = "L-1",
            Customer = "Indústria Exemplo",
            Edition = edition,
            MachineCode = machine,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expires,
            MaxVariables = maxVariables,
        }, _issuer);

    private async Task EndTrialAsync()
    {
        await _env.Get<ISettingsRepository>().SetAsync(LicenseService.TrialSettingKey, DateTimeOffset.UtcNow.AddDays(-31).ToString("O", CultureInfo.InvariantCulture));
        Licenses.Invalidate();
    }

    [Fact]
    public async Task FirstRun_IsTrialWithEverything_ThenFree()
    {
        var trial = await Licenses.GetStatusAsync();
        trial.Edition.ShouldBe(LicenseEdition.Trial);
        trial.Limits.MaxVariables.ShouldBeNull();
        trial.Limits.Features.Count.ShouldBe(Enum.GetValues<LicenseFeature>().Length);
        trial.ExpiresAt!.Value.ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(29.9), DateTimeOffset.UtcNow.AddDays(30.1));
        trial.MachineCode.ShouldBe(Machine);

        await EndTrialAsync();
        var free = await Licenses.GetStatusAsync();
        free.Edition.ShouldBe(LicenseEdition.Free);
        free.Limits.MaxDevices.ShouldBe(2);
        free.Limits.MaxVariables.ShouldBe(10);
        free.Message.ShouldContain("FREE");
    }

    [Fact]
    public async Task Activation_AcceptsOnlySignedLicensesForThisMachine_AndKeepsTheCurrentOneOnFailure()
    {
        var other = await Licenses.ActivateAsync(Issue(LicenseEdition.Enterprise, machine: "ZZZZ-ZZZZ-ZZZZ-ZZZZ"), "admin");
        other.Success.ShouldBeFalse();
        other.Message.ShouldContain(Machine);

        var tampered = Issue(LicenseEdition.Starter);
        var parts = tampered.Split('.');
        var forged = parts[0] + "." + Issue(LicenseEdition.Enterprise).Split('.')[1] + "." + parts[2];
        (await Licenses.ActivateAsync(forged, "admin")).Message.ShouldContain("Assinatura inválida");

        (await Licenses.ActivateAsync(Issue(LicenseEdition.Professional, expires: DateTimeOffset.UtcNow.AddDays(-1)), "admin")).Message.ShouldContain("vencida");
        File.Exists(Licenses.LicensePath).ShouldBeFalse();

        // Com quebras de linha e cabeçalho, como vem de um e-mail ou do arquivo .cclic.
        var text = Issue(LicenseEdition.Enterprise, expires: DateTimeOffset.UtcNow.AddYears(1), maxVariables: 5000);
        var ok = await Licenses.ActivateAsync("# licença\n" + text[..40] + "\n  " + text[40..], "admin");
        ok.Success.ShouldBeTrue(ok.Message);
        ok.Status.Edition.ShouldBe(LicenseEdition.Enterprise);
        ok.Status.Limits.MaxVariables.ShouldBe(5000);
        ok.Status.Customer.ShouldBe("Indústria Exemplo");
        File.Exists(Licenses.LicensePath).ShouldBeTrue();

        // Uma licença ruim depois não derruba a que está valendo.
        (await Licenses.ActivateAsync("lixo", "admin")).Status.Edition.ShouldBe(LicenseEdition.Enterprise);
        Licenses.Invalidate();
        (await Licenses.GetStatusAsync()).Edition.ShouldBe(LicenseEdition.Enterprise);

        var audit = await _env.Get<IAuditRepository>().ListRecentAsync(20);
        audit.Count(a => a.Action == "Ativar licença").ShouldBe(5);
        audit.ShouldAllBe(a => a.Details == null || !a.Details.Contains("eyJ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreeEdition_RefusesNewItemsAndFeatures_AndTheEngineCapsAcquisition_WithoutDeletingAnything()
    {
        var devices = _env.Get<DeviceService>();
        var variables = _env.Get<VariableService>();
        var created = new List<Guid>();
        for (var i = 1; i <= 3; i++)
        {
            var d = (await devices.CreateAsync(TestEnvironment.SimulatedDevice($"Forno {i}"))).Value;
            created.Add(d.Id);
            await variables.CreateAsync(TestEnvironment.SimulatedVariable(d.Id, $"Temperatura {i}"));
        }

        await EndTrialAsync();
        var refused = await devices.CreateAsync(TestEnvironment.SimulatedDevice("Forno 4"));
        refused.IsFailure.ShouldBeTrue();
        refused.ErrorMessage.ShouldContain("até 2 dispositivo(s)");
        var report = await _env.Get<ReportService>().SaveAsync(new ReportDefinition { Name = "R", VariableIds = [Guid.NewGuid()] });
        report.ErrorMessage.ShouldContain("Relatórios programados");

        var engine = _env.Get<AcquisitionEngine>();
        await engine.ReloadConfigurationAsync();
        var statuses = engine.GetDeviceStatuses();
        statuses.Single(s => s.DeviceId == created[2]).State.ShouldBe(DeviceConnectionState.Disabled); // o mais novo fica de fora
        statuses.Count(s => s.State != DeviceConnectionState.Disabled).ShouldBe(2);
        (await devices.ListAsync()).Count.ShouldBe(3); // o cadastro continua inteiro
        (await devices.GetAsync(created[2]))!.Enabled.ShouldBeTrue();

        // Ativar uma licença libera na hora (e o pipe exige "Configurações" para ativar).
        (await Licenses.ActivateAsync(Issue(LicenseEdition.Professional), "admin")).Success.ShouldBeTrue();
        await engine.ReloadConfigurationAsync();
        engine.GetDeviceStatuses().ShouldAllBe(s => s.State != DeviceConnectionState.Disabled);
        PipeAuthorizer.Required(new RuntimeRequest(RuntimeProtocol.Version, 1, RuntimeCommand.License, License: new LicenseRequest(LicenseOperation.Activate, "x"))).ShouldBe(Permission.ManageSettings);
        PipeAuthorizer.Required(new RuntimeRequest(RuntimeProtocol.Version, 1, RuntimeCommand.License, License: new LicenseRequest(LicenseOperation.Status))).ShouldBeNull();
    }
}
