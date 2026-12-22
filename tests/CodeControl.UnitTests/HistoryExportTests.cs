using CodeControl.Application.History;
using CodeControl.Contracts;
using CodeControl.Infrastructure.Export;

namespace CodeControl.UnitTests;

/// <summary>Alinhamento das linhas exportadas e o gerador de PDF próprio (etapa 6).</summary>
public sealed class HistoryExportTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly ExportColumn[] Columns = [new(A, "CLP.Temperatura", 1, true), new(B, "CLP.Pressão", 2, true)];

    private static HistoryRawRow Raw(Guid id, long t, double v, string q = "GOOD") => new(t, id, t, v, null, q);

    private static List<ExportRow> Align(ExportAlignmentOptions options, params HistoryRawRow[] records)
    {
        var aligner = new HistoryRowAligner(Columns, options);
        var rows = new List<ExportRow>();
        foreach (var r in records)
        {
            if (aligner.Push(r) is { } row)
            {
                rows.Add(row);
            }
        }

        if (aligner.Flush() is { } last)
        {
            rows.Add(last);
        }

        return rows;
    }

    [Fact]
    public void Exact_MergesSameTimestamp_AndLeavesMissingCellsEmpty()
    {
        var rows = Align(ExportAlignmentOptions.Default, Raw(A, 1000, 1), Raw(B, 1000, 10), Raw(A, 2000, 2), Raw(B, 3000, 30));

        rows.Count.ShouldBe(3);
        rows[0].Cells[0]!.Value.Number.ShouldBe(1);
        rows[0].Cells[1]!.Value.Number.ShouldBe(10);
        rows[1].Cells[1].ShouldBeNull(); // sem leitura de B em 2000: nada é inventado nem repetido
        rows[2].Cells[0].ShouldBeNull();
    }

    [Fact]
    public void Interval_UsesLastValueInsideEachInterval()
    {
        var rows = Align(new ExportAlignmentOptions(ExportAlignment.Interval, 1000, true),
            Raw(A, 1100, 1), Raw(B, 1200, 10), Raw(A, 1900, 2), Raw(B, 2500, 20));

        rows.Count.ShouldBe(2);
        rows[0].T.ShouldBe(1000);
        rows[0].Cells[0]!.Value.Number.ShouldBe(2);
        rows[0].Cells[1]!.Value.Number.ShouldBe(10);
        rows[1].T.ShouldBe(2000);
        rows[1].Cells[0].ShouldBeNull();
    }

    [Fact]
    public void OnlyCompleteRows_DropsAndCountsIncompleteOnes()
    {
        var aligner = new HistoryRowAligner(Columns, ExportAlignmentOptions.Default with { KeepIncompleteRows = false });
        aligner.Push(Raw(A, 1000, 1)).ShouldBeNull();
        aligner.Push(Raw(B, 1000, 10)).ShouldBeNull();
        aligner.Push(Raw(A, 2000, 2)).ShouldNotBeNull().T.ShouldBe(1000);
        aligner.Flush().ShouldBeNull();
        aligner.DroppedIncomplete.ShouldBe(1);
    }

    [Fact]
    public void Round_UsesEachColumnDecimals_AndKeepsTextAndEmptyCells()
    {
        var row = new ExportRow(0, [new ExportCell(84.80000000000001, null, "GOOD"), null]);
        var rounded = HistoryExportService.Round(row, Columns);
        rounded.Cells[0]!.Value.Number.ShouldBe(84.8);
        rounded.Cells[1].ShouldBeNull();
        HistoryExportService.Round(new ExportRow(0, [new ExportCell(1.005, null, "GOOD"), new ExportCell(null, "x", "GOOD")]), Columns)
            .Cells[1]!.Value.Text.ShouldBe("x");
    }

    [Fact]
    public void OutOfOrderRecords_AreRejected()
    {
        var aligner = new HistoryRowAligner(Columns, ExportAlignmentOptions.Default);
        aligner.Push(Raw(A, 2000, 1));
        Should.Throw<InvalidOperationException>(() => aligner.Push(Raw(A, 1000, 1)));
    }

    [Fact]
    public void Csv_UsesSemicolonAndCommaDecimals_QuotesAndNeutralizesFormulas()
    {
        var dir = Directory.CreateTempSubdirectory("cc-csv-");
        try
        {
            var path = Path.Combine(dir.FullName, "historico.csv");
            using (var writer = new CsvHistoryWriter(path, new CsvOptions(), TimeZoneInfo.Utc))
            {
                writer.WriteHeader(Columns, includeQuality: true);
                writer.WriteRow(new ExportRow(0, [new ExportCell(1.5, null, "GOOD"), new ExportCell(null, "=CMD;x", "BAD")]), Columns, true);
                File.Exists(path).ShouldBeFalse(); // ainda no arquivo parcial
                writer.Complete();
            }

            var bytes = File.ReadAllBytes(path);
            bytes[..3].ShouldBe(new byte[] { 0xEF, 0xBB, 0xBF });
            var lines = File.ReadAllLines(path);
            lines[0].ShouldBe("Data/hora;CLP.Temperatura;CLP.Temperatura (qualidade);CLP.Pressão;CLP.Pressão (qualidade)");
            lines[1].ShouldBe("01/01/1970 00:00:00.000;1,5;GOOD;\"'=CMD;x\";BAD");
            File.Exists(path + ".parcial").ShouldBeFalse();
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Writer_DisposedWithoutComplete_LeavesNoFile_AndKeepsExistingFile()
    {
        var dir = Directory.CreateTempSubdirectory("cc-csv-");
        try
        {
            var path = Path.Combine(dir.FullName, "historico.csv");
            File.WriteAllText(path, "anterior");
            using (var writer = new CsvHistoryWriter(path, new CsvOptions(','), TimeZoneInfo.Utc))
            {
                writer.WriteHeader(Columns, false);
            }

            File.ReadAllText(path).ShouldBe("anterior");
            Directory.GetFiles(dir.FullName).Length.ShouldBe(1);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Pdf_HasValidStructure_AndXrefOffsetsPointToObjects()
    {
        using var stream = new MemoryStream();
        var rows = Enumerable.Range(0, 80).Select(i => (IReadOnlyList<string>)[$"Variável {i}", "1,5", "ação (teste) \\ fim"]).ToList();
        SimplePdfWriter.Write(stream, new PdfReport("Histórico — CLP", ["Período: hoje"], null, 0, 0, ["Variável", "Valor", "Obs."], rows, [2, 1, 2], "CodeControl DataHub"));
        var bytes = stream.ToArray();
        var text = System.Text.Encoding.Latin1.GetString(bytes);

        text.ShouldStartWith("%PDF-1.4");
        text.TrimEnd().ShouldEndWith("%%EOF");
        text.ShouldContain("/Count 3"); // 80 linhas não cabem numa página A4 paisagem

        var startxref = long.Parse(text[(text.LastIndexOf("startxref", StringComparison.Ordinal) + 10)..].Split('\n')[0], System.Globalization.CultureInfo.InvariantCulture);
        text[(int)startxref..].ShouldStartWith("xref");
        var entries = text[(int)startxref..].Split('\n').Skip(3).TakeWhile(l => l.EndsWith(" n ", StringComparison.Ordinal)).ToList();
        entries.Count.ShouldBeGreaterThan(5);
        for (var i = 0; i < entries.Count; i++)
        {
            var offset = int.Parse(entries[i][..10], System.Globalization.CultureInfo.InvariantCulture);
            text[offset..].ShouldStartWith($"{i + 1} 0 obj");
        }
    }

    [Fact]
    public void Pdf_EncodesAccentsAsWinAnsi_AndEscapesSpecialCharacters()
    {
        SimplePdfWriter.Literal("ação (1) \\").ShouldBe("(a\\347\\343o \\(1\\) \\\\)");
        SimplePdfWriter.Literal("—").ShouldBe("(\\227)");
        SimplePdfWriter.Literal("日").ShouldBe("(?)");
    }
}
