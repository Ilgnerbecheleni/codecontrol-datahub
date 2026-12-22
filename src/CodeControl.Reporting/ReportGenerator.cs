using System.Globalization;
using CodeControl.Application.History;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Reports;
using CodeControl.Core.Variables;
using CodeControl.Infrastructure.Export;

namespace CodeControl.Reporting;

/// <summary>Resultado de uma geração: arquivo gravado, ou a mensagem do motivo (nada de arquivo parcial).</summary>
public sealed record GeneratedReport(bool Success, string? FilePath, long Bytes, string? Error, int Variables, long Rows);

/// <summary>
/// Gera o arquivo de um relatório a partir do histórico local. PDF: resumo por variável (sobre os registros brutos)
/// e médias por intervalo. XLSX/CSV: uma linha por intervalo com o último valor gravado de cada variável (mesma
/// regra da exportação manual). Intervalos sem leitura ficam vazios: nada é inventado (seção 17).
/// </summary>
public sealed class ReportGenerator(IStorageRuntime storage, IVariableRepository variables, IDeviceRepository devices, IHistoryTableWriterFactory writers)
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Colunas de variáveis por tabela no PDF (A4 paisagem). Mais variáveis viram outras tabelas.</summary>
    public const int PdfColumnsPerTable = 7;

    public async Task<GeneratedReport> GenerateAsync(ReportDefinition report, DateTimeOffset from, DateTimeOffset to, string filePath, TimeZoneInfo zone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        var all = await variables.ListAsync(ct).ConfigureAwait(false);
        var deviceNames = (await devices.ListAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id, d => d.Name);
        var chosen = report.VariableIds.Select(id => all.FirstOrDefault(v => v.Id == id)).OfType<Core.Variables.Variable>().ToList();
        if (chosen.Count == 0)
        {
            return new GeneratedReport(false, null, 0, "Nenhuma das variáveis do relatório existe mais. Edite o relatório.", 0, 0);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var interval = ReportPlanner.Interval(report, to - from);
        if (report.Format == ReportFormat.Pdf)
        {
            return await PdfAsync(report, chosen, deviceNames, from, to, interval, filePath, zone, ct).ConfigureAwait(false);
        }

        var columns = chosen.Select(v => new ExportColumn(v.Id, Header(v, deviceNames), v.Decimals, v.DataType.IsNumeric() || v.DataType == Core.Variables.DataType.Boolean)).ToList();
        var export = new HistoryExportService(storage, writers);
        var result = await export.ExportAsync(
            new HistoryExportRequest(
                columns,
                from,
                to,
                new ExportAlignmentOptions(ExportAlignment.Interval, (long)interval.TotalMilliseconds, KeepIncompleteRows: true),
                report.Format == ReportFormat.Xlsx ? ExportFormat.Xlsx : ExportFormat.Csv,
                filePath,
                new CsvOptions(),
                IncludeQuality: false,
                RoundToDecimals: true),
            null,
            ct).ConfigureAwait(false);
        return result.Success
            ? new GeneratedReport(true, filePath, new FileInfo(filePath).Length, null, chosen.Count, result.Rows)
            : new GeneratedReport(false, null, 0, result.Error ?? "Falha ao gravar o relatório.", chosen.Count, result.Rows);
    }

    private async Task<GeneratedReport> PdfAsync(
        ReportDefinition report, List<Core.Variables.Variable> chosen, Dictionary<Guid, string> deviceNames,
        DateTimeOffset from, DateTimeOffset to, TimeSpan interval, string filePath, TimeZoneInfo zone, CancellationToken ct)
    {
        var history = await storage.QueryHistoryAsync(new HistoryQuery([.. chosen.Select(v => v.Id)], from, to, (long)interval.TotalMilliseconds, 5000), ct).ConfigureAwait(false);
        if (history.Error is { } error)
        {
            return new GeneratedReport(false, null, 0, $"Não foi possível ler o histórico: {error}", chosen.Count, 0);
        }

        var series = history.Series.ToDictionary(s => s.VariableId);
        string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("dd/MM/yyyy HH:mm", PtBr);

        var stats = new List<IReadOnlyList<string>>();
        foreach (var v in chosen)
        {
            if (!series.TryGetValue(v.Id, out var s) || s.Statistics.Count == 0)
            {
                stats.Add([v.Name, Device(v, deviceNames), v.Unit ?? "", "—", "—", "—", "—", "0", "—"]);
                continue;
            }

            var st = s.Statistics;
            var last = st.Last is { } l ? (s.IsDigital ? (l >= 0.5 ? "Ligado" : "Desligado") : Format(l, s)) : st.LastText ?? "—";
            var bad = st.Count == 0 ? "—" : (100.0 * st.BadCount / st.Count).ToString("0.#", PtBr) + "%";
            stats.Add([v.Name, Device(v, deviceNames), v.Unit ?? "", s.IsDigital ? "—" : Format(st.Min, s), s.IsDigital ? "—" : Format(st.Max, s), Format(st.Avg, s), last, st.Count.ToString("N0", PtBr), bad]);
        }

        // Médias por intervalo: uma linha por início de intervalo, em ordem; variável sem leitura no intervalo fica "—".
        var bucket = history.BucketMs > 0 ? history.BucketMs : (long)interval.TotalMilliseconds;
        var sections = new List<PdfTable>();
        var numeric = chosen.Where(v => series.TryGetValue(v.Id, out var s) && s.IsNumeric).ToList();
        long rows = 0;
        for (var start = 0; start < numeric.Count; start += PdfColumnsPerTable)
        {
            var group = numeric.Skip(start).Take(PdfColumnsPerTable).ToList();
            var byTime = new SortedDictionary<long, string[]>();
            for (var i = 0; i < group.Count; i++)
            {
                var s = series[group[i].Id];
                foreach (var p in s.Points)
                {
                    if (!byTime.TryGetValue(p.T, out var cells))
                    {
                        cells = [.. Enumerable.Repeat("—", group.Count)];
                        byTime[p.T] = cells;
                    }

                    cells[i] = p.Count > 0 ? Format(p.Avg, s) : "—";
                }
            }

            var tableRows = byTime.Select(kv => (IReadOnlyList<string>)[Local(DateTimeOffset.FromUnixTimeMilliseconds(kv.Key)), .. kv.Value]).ToList();
            rows += tableRows.Count;
            var title = (s: start, n: numeric.Count) switch
            {
                { n: <= PdfColumnsPerTable } => $"Média por intervalo de {Describe(TimeSpan.FromMilliseconds(bucket))}",
                _ => $"Média por intervalo de {Describe(TimeSpan.FromMilliseconds(bucket))} ({(start / PdfColumnsPerTable) + 1} de {(numeric.Count + PdfColumnsPerTable - 1) / PdfColumnsPerTable})",
            };
            sections.Add(new PdfTable(
                title,
                ["Início do intervalo", .. group.Select(v => string.IsNullOrWhiteSpace(v.Unit) ? v.Name : $"{v.Name} ({v.Unit})")],
                tableRows.Count == 0 ? [["Sem registros no período", .. Enumerable.Repeat("", group.Count)]] : tableRows,
                [1.4, .. Enumerable.Repeat(1.0, group.Count)]));
        }

        var lines = new List<string>
        {
            $"Período: {Local(from)} até {Local(to)} ({ReportDefinition.PeriodName(report.Period)})",
            $"Variáveis: {chosen.Count} · Agendamento: {report.DescribeSchedule()}",
        };
        if (!string.IsNullOrWhiteSpace(report.Description))
        {
            lines.Insert(0, report.Description.Trim());
        }

        if (report.VariableIds.Count > chosen.Count)
        {
            lines.Add($"Atenção: {report.VariableIds.Count - chosen.Count} variável(is) do relatório não existe(m) mais e foi(ram) ignorada(s).");
        }

        var pdf = new PdfReport(
            report.Name,
            lines,
            null,
            0,
            0,
            ["Variável", "Dispositivo", "Unidade", "Mínimo", "Máximo", "Média", "Último valor", "Registros", "Qualidade ruim"],
            stats,
            [2.2, 1.8, 0.8, 1, 1, 1, 1.2, 0.9, 1],
            $"CodeControl DataHub · {Environment.MachineName} · gerado em {Local(DateTimeOffset.Now)}",
            sections);
        SimplePdfWriter.Write(filePath, pdf);
        return new GeneratedReport(true, filePath, new FileInfo(filePath).Length, null, chosen.Count, rows);
    }

    private static string Device(Core.Variables.Variable v, Dictionary<Guid, string> names) => names.TryGetValue(v.DeviceId, out var n) ? n : "?";

    private static string Header(Core.Variables.Variable v, Dictionary<Guid, string> names) =>
        string.IsNullOrWhiteSpace(v.Unit) ? $"{Device(v, names)} / {v.Name}" : $"{Device(v, names)} / {v.Name} ({v.Unit})";

    private static string Format(double? value, HistorySeries s)
    {
        if (value is not { } v)
        {
            return "—";
        }

        return s.IsDigital ? (100 * v).ToString("0.#", PtBr) + "% ligado" : v.ToString("N" + Math.Clamp(s.Decimals, 0, 6), PtBr);
    }

    public static string Describe(TimeSpan span) => span.TotalMinutes switch
    {
        < 60 => $"{span.TotalMinutes:0} min",
        < 1440 when span.TotalHours == 1 => "1 hora",
        < 1440 => $"{span.TotalHours:0.#} horas".Replace('.', ','),
        _ when span.TotalDays == 1 => "1 dia",
        _ => $"{span.TotalDays:0.#} dias".Replace('.', ','),
    };
}
