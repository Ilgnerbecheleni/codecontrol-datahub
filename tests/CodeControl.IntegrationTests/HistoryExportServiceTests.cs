using CodeControl.Application.History;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Historian.Local;
using CodeControl.Infrastructure.Export;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace CodeControl.IntegrationTests;

/// <summary>Exportação de ponta a ponta: history.db real, leitura paginada pelo motor, alinhamento e arquivo.</summary>
public sealed class HistoryExportServiceTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    private readonly VariableMeta _a = new(Guid.NewGuid(), Guid.NewGuid(), "CLP", "Temperatura", null, DataType.Float64, "°C");
    private readonly VariableMeta _b = new(Guid.NewGuid(), Guid.NewGuid(), "CLP", "Status", null, DataType.String, null);
    private TestEnvironment _env = null!;

    private StorageRuntimeService Storage => _env.Get<StorageRuntimeService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
        Storage.History.Initialize();
        Storage.History.SyncVariables([_a, _b]);
        var records = new List<HistoryRecord>();
        for (var i = 0; i < 25_000; i++)
        {
            records.Add(new HistoryRecord(Guid.NewGuid(), _a.Id, T0.AddSeconds(i), VariableValue.FromNumber(i * 0.5), DataQuality.Good));
            if (i % 2 == 0)
            {
                records.Add(new HistoryRecord(Guid.NewGuid(), _b.Id, T0.AddSeconds(i), VariableValue.FromText($"S{i}"), DataQuality.Good));
            }
        }

        Storage.History.Insert(records, id => id == _a.Id ? DataType.Float64 : DataType.String).Written.ShouldBe(37_500);
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private HistoryExportRequest Request(ExportFormat format, string path, ExportAlignmentOptions alignment) => new(
        [new ExportColumn(_a.Id, "CLP.Temperatura (°C)", 1, true), new ExportColumn(_b.Id, "CLP.Status", 0, false)],
        T0, T0.AddSeconds(25_000), alignment, format, path, new CsvOptions(), IncludeQuality: false);

    [Fact]
    public async Task Csv_ReadsAllPages_AndWritesOneLinePerTimestamp()
    {
        var path = Path.Combine(_env.Root, "export", "historico.csv");
        var service = new HistoryExportService(Storage, new HistoryTableWriterFactory(TimeZoneInfo.Utc));

        var result = await service.ExportAsync(Request(ExportFormat.Csv, path, ExportAlignmentOptions.Default), ct: TestContext.Current.CancellationToken);

        result.Error.ShouldBeNull();
        result.Success.ShouldBeTrue();
        result.Records.ShouldBe(37_500); // mais de uma página de 20 000
        result.Rows.ShouldBe(25_000);
        var lines = File.ReadAllLines(path);
        lines.Length.ShouldBe(25_001);
        lines[1].ShouldEndWith(";0;S0");
        lines[2].ShouldEndWith(";0,5;"); // sem Status em t=1 s: célula vazia
    }

    [Fact]
    public async Task OnlyCompleteRows_SkipsTimestampsWithoutAllVariables()
    {
        var path = Path.Combine(_env.Root, "export", "completas.csv");
        var service = new HistoryExportService(Storage, new HistoryTableWriterFactory(TimeZoneInfo.Utc));

        var result = await service.ExportAsync(Request(ExportFormat.Csv, path, ExportAlignmentOptions.Default with { KeepIncompleteRows = false }), ct: TestContext.Current.CancellationToken);

        result.Rows.ShouldBe(12_500);
        result.DroppedIncomplete.ShouldBe(12_500);
    }

    [Fact]
    public async Task Xlsx_IsReadableSpreadsheet_WithDatesAndNumbers()
    {
        var path = Path.Combine(_env.Root, "export", "historico.xlsx");
        var service = new HistoryExportService(Storage, new HistoryTableWriterFactory(TimeZoneInfo.Utc));

        var result = await service.ExportAsync(Request(ExportFormat.Xlsx, path, new ExportAlignmentOptions(ExportAlignment.Interval, 60_000, true)), ct: TestContext.Current.CancellationToken);

        result.Success.ShouldBeTrue(result.Error);
        result.Rows.ShouldBe(417); // 25 000 s em intervalos de 1 min
        using var doc = SpreadsheetDocument.Open(path, false);
        var sheet = doc.WorkbookPart!.WorksheetParts.Single().Worksheet!;
        var rows = sheet.Descendants<Row>().ToList();
        rows.Count.ShouldBe(418);
        rows[0].Elements<Cell>().First().InnerText.ShouldBe("Data/hora");
        var first = rows[1].Elements<Cell>().ToList();
        DateTime.FromOADate(double.Parse(first[0].CellValue!.Text, System.Globalization.CultureInfo.InvariantCulture))
            .ShouldBe(T0.UtcDateTime, TimeSpan.FromMilliseconds(1));
        double.Parse(first[1].CellValue!.Text, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(29.5); // último valor do 1º minuto (t=59 s)
        first[2].InnerText.ShouldBe("S58");
    }

    [Fact]
    public async Task Cancellation_LeavesNoFile()
    {
        var path = Path.Combine(_env.Root, "export", "cancelado.csv");
        var service = new HistoryExportService(Storage, new HistoryTableWriterFactory(TimeZoneInfo.Utc));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await service.ExportAsync(Request(ExportFormat.Csv, path, ExportAlignmentOptions.Default), ct: cts.Token);

        result.Cancelled.ShouldBeTrue();
        File.Exists(path).ShouldBeFalse();
        File.Exists(path + ".parcial").ShouldBeFalse();
    }
}
