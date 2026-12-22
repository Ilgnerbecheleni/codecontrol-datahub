using System.IO;
using System.Windows;
using CodeControl.Application.History;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.History;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 6 no teste de fumaça: a tela Históricos consulta o histórico gravado durante o próprio teste (simulador e
/// Modbus TCP), desenha o gráfico, preenche tabela e estatísticas e exporta CSV, XLSX, PNG e PDF de verdade.
/// No CI do modo serviço, a consulta passa pelo pipe até o serviço do Windows.
/// </summary>
internal sealed partial class SmokeTest
{
    private async Task CaptureHistoryAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        shell.Open("history");
        await Task.Delay(1200);
        if (shell.SelectedDocument is not HistoryViewModel page)
        {
            RecordFailure("A tela Históricos não abriu.");
            return;
        }

        await CaptureAsync(window, "60-historico-vazio.png");

        string[] wanted = ["Temperatura do forno", "Velocidade da esteira", "Bomba ligada", "Temperatura (Modbus)", "Pressão (Modbus)"];
        foreach (var option in page.Variables.Where(v => wanted.Contains(v.Name)))
        {
            option.IsSelected = true;
        }

        var selected = page.SelectedVariables.Count;
        Check(selected >= 3, $"Esperadas ao menos 3 variáveis para o histórico, encontradas {selected}.");
        page.SelectedPeriod = page.Periods.First(p => p.Key == "15m");
        await page.QueryCommand.ExecuteAsync(null);
        Check(page.ErrorText is null, "Consulta do histórico: " + page.ErrorText);
        Check(page.HasResult, "A consulta do histórico deveria trazer dados gravados durante o teste.");
        Check(page.SeriesItems.Count == selected, $"Esperadas {selected} séries, vieram {page.SeriesItems.Count}.");
        foreach (var item in page.SeriesItems)
        {
            Check(item.Series.Statistics.Count > 0, $"Série {item.Title} sem registros.");
        }

        if (page.SeriesItems.FirstOrDefault(s => s.Series.IsDigital) is { } pump)
        {
            Check(pump.Series.Statistics.OnTimeMs is not null && pump.Series.Statistics.Activations is not null, "Variável digital deveria ter tempo ligado e acionamentos.");
        }

        Log($"Históricos: {page.ResultSummary}");
        await Task.Delay(1200);

        // Cursor no meio do período (o mesmo cálculo que o movimento do mouse usa).
        var withData = page.SeriesItems.First(s => s.HasData);
        page.UpdateCursor(withData.Xs[withData.Xs.Length / 2]);
        Check(page.CursorText.Length > 0, "O cursor do gráfico deveria mostrar os valores.");
        await CaptureAsync(window, "61-historico-grafico.png");

        page.SelectedChartKind = page.ChartKinds.First(k => k.Value == HistoryChartKind.Area);
        page.SeriesItems[^1].IsVisible = false;
        await Task.Delay(800);
        await CaptureAsync(window, "62-historico-area-legenda.png");
        page.SeriesItems[^1].IsVisible = true;
        page.SelectedChartKind = page.ChartKinds[0];

        page.ShowSectionCommand.Execute("table");
        await Task.Delay(800);
        Check(page.Table is { Count: > 0 }, "A tabela do histórico deveria ter linhas.");
        await CaptureAsync(window, "63-historico-tabela.png");

        page.ShowSectionCommand.Execute("stats");
        await Task.Delay(800);
        await CaptureAsync(window, "64-historico-estatisticas.png");
        page.ShowSectionCommand.Execute("chart");

        // Exportações reais, para conferir os arquivos no CI.
        var exports = Path.Combine(OutputDirectory, "exportacoes");
        Directory.CreateDirectory(exports);
        var csv = Path.Combine(exports, "historico.csv");
        var csvResult = await page.ExportTableToAsync(ExportFormat.Csv, csv);
        Check(csvResult is { Success: true, Rows: > 0 }, "Exportar CSV: " + (csvResult?.Error ?? page.ExportResult));
        Check(File.Exists(csv) && File.ReadLines(csv).Skip(1).Any(), "CSV exportado vazio.");

        page.SelectedAlignment = page.Alignments.First(a => a.Value == ExportAlignment.Interval);
        page.AlignmentSeconds = "10";
        page.IncludeQuality = true;
        var xlsx = Path.Combine(exports, "historico.xlsx");
        var xlsxResult = await page.ExportTableToAsync(ExportFormat.Xlsx, xlsx);
        Check(xlsxResult is { Success: true, Rows: > 0 }, "Exportar XLSX: " + (xlsxResult?.Error ?? page.ExportResult));
        await CaptureAsync(window, "65-historico-exportado.png");

        var png = Path.Combine(exports, "historico.png");
        Check(page.ExportPngTo(png) && new FileInfo(png).Length > 10_000, "Exportar PNG: " + page.ExportResult);
        var pdf = Path.Combine(exports, "historico.pdf");
        Check(page.ExportPdfTo(pdf) && File.ReadAllBytes(pdf).AsSpan(0, 5).SequenceEqual("%PDF-"u8), "Exportar PDF: " + page.ExportResult);
        Log($"Exportações: CSV {csvResult?.Rows} linha(s), XLSX {xlsxResult?.Rows} linha(s), PNG {new FileInfo(png).Length:N0} bytes, PDF {new FileInfo(pdf).Length:N0} bytes.");

        // Período personalizado com agregação fixa e tema claro.
        page.SelectedPeriod = page.Periods.First(p => p.Span is null);
        var now = DateTime.Now;
        page.CustomFromDate = now.AddMinutes(-10).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        page.CustomFromTime = now.AddMinutes(-10).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        page.CustomToDate = now.AddMinutes(1).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        page.CustomToTime = now.AddMinutes(1).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        page.SelectedAggregation = page.Aggregations.First(a => a.Value == 10_000);
        await page.QueryCommand.ExecuteAsync(null);
        Check(page.ErrorText is null && page.HasResult, "Consulta com período personalizado: " + page.ErrorText);
        Check(page.Result?.BucketMs == 10_000, $"Agregação de 10 s esperada, veio {page.Result?.BucketMs} ms.");
        services.GetRequiredService<ThemeService>().Apply(AppTheme.Light);
        await Task.Delay(1000);
        shell.Open("overview");
        await Task.Delay(300);
        shell.Open("history");
        await Task.Delay(1000);
        await CaptureAsync(window, "66-historico-personalizado-claro.png");
        services.GetRequiredService<ThemeService>().Apply(AppTheme.Dark);
    }
}
