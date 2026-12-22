using CodeControl.Application.Dashboards;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Dashboards;
using CodeControl.Core.Storage;
using CodeControl.Infrastructure.Export;
using CodeControl.Infrastructure.Paths;

namespace CodeControl.IntegrationTests;

/// <summary>Cadastro de dashboards (etapa 6): validação, persistência do layout em JSON, duplicar, excluir e imagens.</summary>
public sealed class DashboardTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;
    private Guid _deviceId;
    private Guid _variableId;

    private DashboardService Service => _env.Get<DashboardService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        _deviceId = device.Id;
        _variableId = (await _env.Get<VariableService>().CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Nível"))).Value.Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private Dashboard Sample(string name = "Linha 1") => new()
    {
        Name = name,
        Widgets =
        [
            new DashboardWidget
            {
                Kind = WidgetKind.Gauge, X = 20, Y = 20, Width = 300, Height = 240, Title = "Nível do tanque", VariableId = _variableId,
                Min = 0, Max = 100, Decimals = 1, ColorRules = [new ColorRule(ConditionOperator.GreaterThan, 90, "#EF4444")],
            },
            new DashboardWidget { Kind = WidgetKind.CommunicationIndicator, X = 340, Y = 20, Title = "CLP", DeviceId = _deviceId },
            new DashboardWidget { Kind = WidgetKind.Text, X = 20, Y = 300, Width = 600, Height = 60, Text = "Turno A", FontSize = 32 },
        ],
    };

    [Fact]
    public async Task Save_PersistsLayoutAndWidgets_AndAudits()
    {
        var saved = await Service.SaveAsync(Sample());
        saved.IsSuccess.ShouldBeTrue(saved.ErrorMessage);

        var reloaded = (await Service.GetAsync(saved.Value.Id)).ShouldNotBeNull();
        reloaded.Widgets.Count.ShouldBe(3);
        var gauge = reloaded.Widgets[0];
        gauge.Kind.ShouldBe(WidgetKind.Gauge);
        gauge.VariableId.ShouldBe(_variableId);
        gauge.ColorRules.ShouldHaveSingleItem().Color.ShouldBe("#EF4444");
        gauge.ColorFor(95).ShouldBe("#EF4444");
        gauge.ColorFor(50).ShouldBe(gauge.Color);
        reloaded.SortOrder.ShouldBe(1);
        (await _env.Get<IAuditRepository>().ListRecentAsync(20)).ShouldContain(a => a.Action == "Criar dashboard");
    }

    [Fact]
    public async Task Validation_RejectsMissingVariable_OutOfCanvas_BadColor_AndDuplicateName()
    {
        (await Service.SaveAsync(Sample())).IsSuccess.ShouldBeTrue();

        var bad = Sample();
        bad.Widgets[0].VariableId = null;
        bad.Widgets[1].X = 1500;
        bad.Widgets[1].Width = 300;
        bad.Widgets[2].Color = "vermelho";
        var result = await Service.SaveAsync(bad);

        result.IsFailure.ShouldBeTrue();
        var messages = string.Join(" | ", result.Errors.Select(e => e.Message));
        messages.ShouldContain("Escolha a variável");
        messages.ShouldContain("fora da área");
        messages.ShouldContain("#RRGGBB");
        messages.ShouldContain("Já existe um dashboard");
    }

    [Fact]
    public async Task Duplicate_And_Delete()
    {
        var original = (await Service.SaveAsync(Sample())).Value;
        var copy = await Service.DuplicateAsync(original.Id);
        copy.IsSuccess.ShouldBeTrue(copy.ErrorMessage);
        copy.Value.Name.ShouldBe("Linha 1 (cópia)");
        copy.Value.Widgets.Select(w => (w.X, w.Y)).ShouldBe(original.Widgets.Select(w => (w.X, w.Y)));
        copy.Value.Widgets[0].Id.ShouldNotBe(original.Widgets[0].Id);
        copy.Value.SortOrder.ShouldBe(2);

        (await Service.DeleteAsync(original.Id)).IsSuccess.ShouldBeTrue();
        (await Service.ListAsync()).ShouldHaveSingleItem().Id.ShouldBe(copy.Value.Id);
    }

    [Fact]
    public async Task ImageStore_AcceptsPngByContent_AndRejectsOtherFiles()
    {
        var store = new DashboardImageStore(_env.Get<AppPaths>());
        var png = Path.Combine(_env.Root, "logo.png");
        await File.WriteAllBytesAsync(png, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]);
        var fake = Path.Combine(_env.Root, "virus.png");
        await File.WriteAllTextAsync(fake, "MZ não é imagem");

        var imported = await store.ImportAsync(png);
        imported.IsSuccess.ShouldBeTrue(imported.ErrorMessage);
        imported.Value.ShouldEndWith(".png");
        store.Resolve(imported.Value).ShouldNotBeNull();
        store.Resolve("../config.db").ShouldBeNull();
        (await store.ImportAsync(fake)).IsFailure.ShouldBeTrue();

        var dashboard = Sample();
        dashboard.Widgets.Add(new DashboardWidget { Kind = WidgetKind.Image, X = 700, Y = 20, ImageFile = imported.Value });
        (await Service.SaveAsync(dashboard)).IsSuccess.ShouldBeTrue();
        dashboard.Widgets[^1].ImageFile = "../../segredo.png";
        (await Service.SaveAsync(dashboard)).IsFailure.ShouldBeTrue();
    }
}
