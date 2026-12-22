using System.IO;
using System.Windows;
using CodeControl.Application.Reports;
using CodeControl.Application.Variables;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Reports;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Reports;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Relatórios programados no teste de fumaça: cadastra um PDF diário com e-mail e um Excel manual, gera os dois
/// pelo motor (no serviço, quando instalado), confere os arquivos e captura a tela e o editor.
/// </summary>
internal sealed partial class SmokeTest
{
    private async Task CaptureReportsAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        var reports = services.GetRequiredService<ReportService>();
        var variables = (await services.GetRequiredService<VariableService>().ListAsync()).Where(v => v.StoreHistory).ToList();
        var ids = variables.Where(v => v.Name is "Temperatura do forno" or "Velocidade da esteira" or "Peças produzidas" or "Bomba ligada").Select(v => v.Id).ToList();
        Check(ids.Count >= 3, $"Esperadas ao menos 3 variáveis com histórico para o relatório, encontradas {ids.Count}.");
        var groups = await services.GetRequiredService<INotificationGroupRepository>().ListAsync();
        var group = groups.Count > 0 ? groups[0] : null;

        var daily = await reports.SaveAsync(new ReportDefinition
        {
            Name = "Produção do turno",
            Description = "Temperatura, esteira e peças da linha 1",
            VariableIds = ids,
            Period = ReportPeriod.LastHour,
            Format = ReportFormat.Pdf,
            IntervalMinutes = 1,
            Schedule = ReportScheduleKind.Daily,
            Time = "06:00",
            NotificationGroupId = group?.Id,
        });
        Check(daily.IsSuccess, "Salvar relatório PDF: " + daily.ErrorMessage);
        var sheet = await reports.SaveAsync(new ReportDefinition
        {
            Name = "Planilha da linha 1",
            VariableIds = ids,
            Period = ReportPeriod.Last8Hours,
            Format = ReportFormat.Xlsx,
            Schedule = ReportScheduleKind.Weekly,
            DayOfWeek = DayOfWeek.Monday,
            Time = "07:30",
        });
        Check(sheet.IsSuccess, "Salvar relatório Excel: " + sheet.ErrorMessage);
        var manual = await reports.SaveAsync(new ReportDefinition { Name = "Consulta rápida (CSV)", VariableIds = ids, Period = ReportPeriod.Today, Format = ReportFormat.Csv, Schedule = ReportScheduleKind.Manual });
        Check(manual.IsSuccess, "Salvar relatório CSV: " + manual.ErrorMessage);

        shell.Open("reports");
        await Task.Delay(1200);
        if (shell.SelectedDocument is not ReportsViewModel page)
        {
            RecordFailure("A tela Relatórios não abriu.");
            return;
        }

        foreach (var report in new[] { daily, sheet })
        {
            if (!report.IsSuccess)
            {
                continue;
            }

            await page.RunNowAsync(page.Reports.FirstOrDefault(r => r.Report.Id == report.Value.Id));
            var run = page.Runs.FirstOrDefault(r => r.Run.ReportId == report.Value.Id);
            Check(run is { Run.Success: true }, $"Gerar \"{report.Value.Name}\": {run?.Run.Error ?? page.Message}");
            if (run?.Run.FilePath is { } path)
            {
                Check(File.Exists(path) && new FileInfo(path).Length > 500, $"O arquivo do relatório deveria existir: {path}");
                var head = new byte[4];
                await using (var file = File.OpenRead(path))
                {
                    await file.ReadExactlyAsync(head);
                }

                var expected = report.Value.Format == ReportFormat.Pdf ? "%PDF"u8.ToArray() : "PK\u0003\u0004"u8.ToArray();
                Check(head.AsSpan().SequenceEqual(expected), $"Conteúdo inesperado no arquivo {Path.GetFileName(path)}.");
                Log($"Relatório gerado: {path} ({new FileInfo(path).Length} bytes){(run.Run.Emailed ? ", e-mail na fila" : "")}.");
            }
        }

        if (group is not null && daily.IsSuccess)
        {
            Check(page.Runs.Any(r => r.Run.ReportId == daily.Value.Id && r.Run.Emailed), "O relatório com grupo deveria colocar o e-mail com anexo na fila.");
        }

        Check(page.Reports.Count == 3, $"Esperados 3 relatórios na tela, encontrados {page.Reports.Count}.");
        Check(page.Reports.Any(r => r.Name == "Produção do turno" && r.NextRun != "—"), "O relatório diário deveria mostrar a próxima geração.");
        page.SelectedReport = page.Reports.FirstOrDefault(r => r.Name == "Produção do turno");
        await Task.Delay(500);
        await CaptureAsync(window, "97-relatorios.png");

        if (daily.IsSuccess)
        {
            var editor = services.GetRequiredService<ReportEditorViewModel>();
            await editor.InitializeAsync(daily.Value);
            Check(editor.Variables.Count(v => v.IsChecked) == ids.Count, "O editor deveria marcar as variáveis do relatório.");
            await CaptureDialogAsync(new EditorDialogWindow { DataContext = editor, Owner = window, Width = 860, Height = 760 }, "98-editor-relatorio.png");
        }
    }
}
