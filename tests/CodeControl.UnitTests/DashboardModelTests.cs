using CodeControl.Core.Dashboards;
using CodeControl.Core.Storage;

namespace CodeControl.UnitTests;

/// <summary>Regras do modelo de dashboard (etapa 6): validação, cores condicionais e nome seguro de imagem.</summary>
public sealed class DashboardModelTests
{
    private static Dashboard Valid() => new()
    {
        Name = "Linha 1",
        Widgets = [new DashboardWidget { Kind = WidgetKind.NumericIndicator, X = 10, Y = 10, Width = 200, Height = 100, VariableId = Guid.NewGuid() }],
    };

    [Fact]
    public void ValidDashboardHasNoErrors() => Valid().Validate().ShouldBeEmpty();

    [Fact]
    public void RequiresNameAndVariable()
    {
        var d = Valid();
        d.Name = " ";
        d.Widgets[0].VariableId = null;
        var errors = d.Validate().Select(e => e.Message).ToList();
        errors.ShouldContain("Informe o nome do dashboard.");
        errors.ShouldContain(m => m.Contains("Escolha a variável", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsWidgetOutsideCanvas()
    {
        var d = Valid();
        d.Widgets[0].X = d.CanvasWidth - 50;
        d.Validate().ShouldContain(e => e.Message.Contains("fora da área", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("#12AB9F", true)]
    [InlineData("12AB9F", false)]
    [InlineData("#12AB9", false)]
    [InlineData("red", false)]
    [InlineData("#12AB9F;", false)]
    public void ColorFormat(string color, bool ok) => Dashboard.IsColor(color).ShouldBe(ok);

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef.png", true)]
    [InlineData("../../segredo.png", false)]
    [InlineData("C:\\Windows\\a.png", false)]
    [InlineData("0123456789abcdef0123456789abcdef.exe", false)]
    public void ImageFileMustBeStoreGeneratedName(string file, bool ok)
    {
        var d = Valid();
        d.Widgets.Add(new DashboardWidget { Kind = WidgetKind.Image, X = 0, Y = 200, Width = 100, Height = 100, ImageFile = file });
        d.Validate().Any().ShouldBe(!ok);
    }

    [Fact]
    public void FirstMatchingColorRuleWins()
    {
        var w = new DashboardWidget
        {
            Color = "#22C55E",
            ColorRules = [new ColorRule(ConditionOperator.GreaterThan, 90, "#EF4444"), new ColorRule(ConditionOperator.GreaterThan, 70, "#F59E0B")],
        };
        w.ColorFor(95).ShouldBe("#EF4444");
        w.ColorFor(80).ShouldBe("#F59E0B");
        w.ColorFor(50).ShouldBe("#22C55E");
        w.ColorFor(null).ShouldBe("#22C55E");
        w.ColorFor(double.NaN).ShouldBe("#22C55E");
    }

    [Fact]
    public void RangeMustBeIncreasing()
    {
        var d = Valid();
        d.Widgets[0].Kind = WidgetKind.Gauge;
        d.Widgets[0].Min = 100;
        d.Widgets[0].Max = 0;
        d.Validate().ShouldContain(e => e.Message.Contains("máximo precisa ser maior", StringComparison.Ordinal));
    }
}
