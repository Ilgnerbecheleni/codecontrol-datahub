using System.Windows;
using CodeControl.Core.Dashboards;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Dashboards;
using CodeControl.Desktop.Views.Dashboards;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 6 no teste de fumaça: monta um dashboard pelo editor (os mesmos comandos dos botões), salva no banco,
/// confere que os componentes mostram valores ao vivo e o histórico, e captura visualização, edição e tela cheia.
/// </summary>
internal sealed partial class SmokeTest
{
    private async Task CaptureDashboardsAsync(Window window, ShellViewModel shell)
    {
        shell.Open("dashboards");
        await Task.Delay(1000);
        if (shell.SelectedDocument is not DashboardsViewModel page)
        {
            RecordFailure("A tela Dashboards não abriu.");
            return;
        }

        await CaptureAsync(window, "70-dashboards-vazio.png");
        Log("Dashboards: criando…");
        await page.NewCommand.ExecuteAsync(null);
        Check(page.IsEditing && page.HasDashboard, "Novo dashboard deveria abrir em edição.");
        if (!page.IsEditing)
        {
            return;
        }

        page.DashboardName = "Linha 1 · Forno e utilidades";
        Guid? Var(string name) => page.VariableOptions.FirstOrDefault(o => o.Text.EndsWith("· " + name, StringComparison.Ordinal))?.Value;

        WidgetViewModel Add(WidgetKind kind, double x, double y, double w, double h, string? variable = null, string? title = null)
        {
            page.AddWidgetCommand.Execute(WidgetCatalog.Of(kind));
            var widget = page.Widgets[^1];
            widget.X = x;
            widget.Y = y;
            widget.Width = w;
            widget.Height = h;
            if (variable is not null)
            {
                widget.VariableId = Var(variable);
                Check(widget.VariableId is not null || (_modbusDevice is null && variable.Contains("Modbus", StringComparison.Ordinal)), $"Variável '{variable}' não encontrada para o dashboard.");
            }

            if (title is not null)
            {
                widget.Title = title;
            }

            return widget;
        }

        var text = Add(WidgetKind.Text, 20, 20, 760, 70);
        text.Text = "Linha 1 · Forno e utilidades";
        var temperature = Add(WidgetKind.NumericIndicator, 20, 110, 300, 160, "Temperatura do forno");
        temperature.AddColorRule();
        temperature.ColorRules[0].Operator = DashboardOptions.Operators.First(o => o.Value == Core.Storage.ConditionOperator.GreaterThan);
        temperature.ColorRules[0].ValueText = "810";
        var gauge = Add(WidgetKind.Gauge, 340, 110, 300, 250, "Velocidade da esteira");
        gauge.MinText = "10";
        gauge.MaxText = "14";
        Add(WidgetKind.DigitalIndicator, 660, 110, 260, 120, "Bomba ligada");
        Add(WidgetKind.Tank, 940, 20, 220, 340, "Nível");
        Add(WidgetKind.Thermometer, 1180, 20, 160, 340, "Temperatura (Modbus)");
        Add(WidgetKind.ProgressBar, 20, 290, 300, 110, "Pressão (Modbus)");
        var comm = Add(WidgetKind.CommunicationIndicator, 660, 250, 260, 110);
        comm.DeviceId = page.DeviceOptions.FirstOrDefault(o => o.Text.Contains("Modbus", StringComparison.Ordinal))?.Value;
        Add(WidgetKind.RealtimeChart, 20, 420, 620, 260, "Temperatura do forno");
        Add(WidgetKind.HistoryChart, 660, 380, 680, 300, "Pressão (Modbus)");
        Add(WidgetKind.HourMeter, 1360, 20, 220, 160, "Bomba ligada");
        Add(WidgetKind.Counter, 1360, 200, 220, 160, "Bomba ligada", "Partidas da bomba");
        var table = Add(WidgetKind.VariableTable, 20, 700, 900, 180);
        page.SelectedWidget = table;
        foreach (var option in page.TableVariables.Where(v => v.Text.Contains("Modbus", StringComparison.Ordinal)).Take(5))
        {
            option.IsSelected = true;
        }

        Add(WidgetKind.NumericIndicator, 940, 700, 300, 180, "Contador (Modbus)");
        page.SelectedWidget = temperature;
        page.Refresh();
        await Task.Delay(1500);
        await CaptureAsync(window, "71-dashboard-editor.png");

        Log("Dashboards: salvando…");
        var saved = await page.SaveAsync();
        Check(saved, "Salvar o dashboard: " + page.Message + " " + string.Join("; ", page.Errors));
        Check(!page.IsEditing, "Depois de salvar, o dashboard deveria voltar à visualização.");
        Log("Dashboards: histórico dos componentes…");
        await page.RefreshHistoryAsync();
        for (var i = 0; i < 6; i++)
        {
            page.Refresh();
            await Task.Delay(500);
        }

        var withValue = page.Widgets.Count(w => w.UsesVariable && w.HasValue);
        Check(withValue >= 6, $"Esperados ao menos 6 componentes com valor ao vivo, vieram {withValue}.");
        Check(page.Widgets.Count == 14, $"Esperados 14 componentes no dashboard salvo, vieram {page.Widgets.Count}.");
        Log($"Dashboards: '{page.SelectedDashboard?.Name}' com {page.Widgets.Count} componentes, {withValue} com valor.");
        await CaptureAsync(window, "72-dashboard-visualizacao.png");

        Log("Dashboards: tela cheia…");
        var full = new DashboardFullScreenWindow { DataContext = page, WindowState = WindowState.Normal, Width = 1440, Height = 900 };
        await CaptureDialogAsync(full, "73-dashboard-tela-cheia.png");

        Log("Dashboards: duplicando…");
        await page.DuplicateCommand.ExecuteAsync(null);
        Check(page.Dashboards.Count == 2, "Duplicar deveria criar um segundo dashboard.");
        page.RotateNext();
        Check(page.SelectedDashboard is not null, "Rotação deveria manter um dashboard selecionado.");
    }
}
