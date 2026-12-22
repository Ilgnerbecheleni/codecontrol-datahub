using System.Globalization;
using System.Text;
using CodeControl.Application.History;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace CodeControl.Infrastructure.Export;

public sealed class HistoryTableWriterFactory : IHistoryTableWriterFactory
{
    private readonly TimeZoneInfo _zone;

    public HistoryTableWriterFactory()
        : this(TimeZoneInfo.Local)
    {
    }

    public HistoryTableWriterFactory(TimeZoneInfo zone) => _zone = zone;

    public IHistoryTableWriter Create(ExportFormat format, string path, CsvOptions csv) => format switch
    {
        ExportFormat.Csv => new CsvHistoryWriter(path, csv, _zone),
        ExportFormat.Xlsx => new XlsxHistoryWriter(path, _zone),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Formato de exportação desconhecido."),
    };
}

/// <summary>
/// Grava em "arquivo.ext.parcial" e só renomeia no fim: um erro ou cancelamento nunca deixa um arquivo pela metade
/// com o nome que o usuário escolheu (e um arquivo existente só é substituído quando o novo está completo).
/// </summary>
public abstract class TempFileWriter : IHistoryTableWriter
{
    private bool _completed;
    private bool _disposed;

    protected TempFileWriter(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FinalPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(FinalPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        TempPath = FinalPath + ".parcial";
    }

    protected string FinalPath { get; }

    protected string TempPath { get; }

    public const string TimeHeader = "Data/hora";

    public abstract void WriteHeader(IReadOnlyList<ExportColumn> columns, bool includeQuality);

    public abstract void WriteRow(ExportRow row, IReadOnlyList<ExportColumn> columns, bool includeQuality);

    public void Complete()
    {
        CloseOutput();
        File.Move(TempPath, FinalPath, overwrite: true);
        _completed = true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_completed)
        {
            try
            {
                CloseOutput();
            }
            finally
            {
                if (File.Exists(TempPath))
                {
                    File.Delete(TempPath);
                }
            }
        }

        GC.SuppressFinalize(this);
    }

    protected abstract void CloseOutput();

    protected static string QualityHeader(ExportColumn column) => $"{column.Header} (qualidade)";
}

/// <summary>CSV com separador configurável e BOM UTF-8 opcional. Linhas terminam em CRLF (padrão RFC 4180).</summary>
public sealed class CsvHistoryWriter : TempFileWriter
{
    private readonly CsvOptions _options;
    private readonly TimeZoneInfo _zone;
    private readonly CultureInfo _numbers;
    private readonly StringBuilder _line = new();
    private StreamWriter? _writer;

    public CsvHistoryWriter(string path, CsvOptions options, TimeZoneInfo zone)
        : base(path)
    {
        _options = options;
        _zone = zone;
        _numbers = options.UsesInvariantNumbers ? CultureInfo.InvariantCulture : PtBr;
        _writer = new StreamWriter(TempPath, false, new UTF8Encoding(options.Utf8Bom), 1 << 16) { NewLine = "\r\n" };
    }

    private static CultureInfo PtBr { get; } = CultureInfo.GetCultureInfo("pt-BR");

    public override void WriteHeader(IReadOnlyList<ExportColumn> columns, bool includeQuality)
    {
        _line.Clear();
        Append(TimeHeader, text: true);
        foreach (var column in columns)
        {
            Append(column.Header, text: true);
            if (includeQuality)
            {
                Append(QualityHeader(column), text: true);
            }
        }

        Flush();
    }

    public override void WriteRow(ExportRow row, IReadOnlyList<ExportColumn> columns, bool includeQuality)
    {
        _line.Clear();
        var local = TimeZoneInfo.ConvertTime(row.Time, _zone);
        Append(local.ToString("dd/MM/yyyy HH:mm:ss.fff", CultureInfo.InvariantCulture), text: false);
        for (var i = 0; i < columns.Count; i++)
        {
            var cell = row.Cells[i];
            if (cell is { Number: { } n })
            {
                Append(n.ToString(_numbers), text: false);
            }
            else
            {
                Append(cell?.Text ?? string.Empty, text: true);
            }

            if (includeQuality)
            {
                Append(cell?.Quality ?? string.Empty, text: false);
            }
        }

        Flush();
    }

    protected override void CloseOutput()
    {
        _writer?.Dispose();
        _writer = null;
    }

    private void Append(string value, bool text)
    {
        if (_line.Length > 0)
        {
            _line.Append(_options.Separator);
        }

        // Proteção contra fórmula: texto vindo de um equipamento ou tópico MQTT que comece com "=", "+", "-" ou "@"
        // seria executado pelo Excel. Um apóstrofo na frente faz o Excel tratar como texto.
        if (text && value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        var quote = value.Contains(_options.Separator, StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal);
        if (quote)
        {
            _line.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        else
        {
            _line.Append(value);
        }
    }

    private void Flush() => _writer!.WriteLine(_line);
}

/// <summary>
/// XLSX em fluxo (OpenXmlWriter, sem montar a planilha inteira na memória). Datas são números de data do Excel com
/// formato de exibição; números ficam numéricos para fórmulas e gráficos.
/// </summary>
public sealed class XlsxHistoryWriter : TempFileWriter
{
    private const uint DateStyle = 1;
    private const uint HeaderStyle = 2;

    private readonly TimeZoneInfo _zone;
    private SpreadsheetDocument? _document;
    private OpenXmlWriter? _writer;

    public XlsxHistoryWriter(string path, TimeZoneInfo zone)
        : base(path)
    {
        _zone = zone;
        _document = SpreadsheetDocument.Create(TempPath, SpreadsheetDocumentType.Workbook);
        var workbook = _document.AddWorkbookPart();
        workbook.Workbook = new Workbook(new Sheets(new Sheet { Id = "rIdSheet1", SheetId = 1, Name = "Histórico" }));
        var styles = workbook.AddNewPart<WorkbookStylesPart>();
        styles.Stylesheet = CreateStylesheet();
        var sheet = workbook.AddNewPart<WorksheetPart>("rIdSheet1");
        _writer = OpenXmlWriter.Create(sheet);
        _writer.WriteStartElement(new Worksheet());
    }

    public override void WriteHeader(IReadOnlyList<ExportColumn> columns, bool includeQuality)
    {
        var w = _writer!;
        w.WriteElement(new SheetViews(new SheetView(
            new Pane { VerticalSplit = 1, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen })
        { WorkbookViewId = 0 }));
        var count = 1 + (columns.Count * (includeQuality ? 2 : 1));
        var cols = new Columns(new Column { Min = 1, Max = 1, Width = 24, CustomWidth = true });
        if (count > 1)
        {
            cols.Append(new Column { Min = 2, Max = (uint)count, Width = 18, CustomWidth = true });
        }

        w.WriteElement(cols);
        w.WriteStartElement(new SheetData());
        w.WriteStartElement(new Row());
        Text(TimeHeader, HeaderStyle);
        foreach (var column in columns)
        {
            Text(column.Header, HeaderStyle);
            if (includeQuality)
            {
                Text(QualityHeader(column), HeaderStyle);
            }
        }

        w.WriteEndElement();
    }

    public override void WriteRow(ExportRow row, IReadOnlyList<ExportColumn> columns, bool includeQuality)
    {
        var w = _writer!;
        w.WriteStartElement(new Row());
        var local = TimeZoneInfo.ConvertTime(row.Time, _zone).DateTime;
        w.WriteElement(new Cell { StyleIndex = DateStyle, CellValue = new CellValue(local.ToOADate()) });
        for (var i = 0; i < columns.Count; i++)
        {
            var cell = row.Cells[i];
            if (cell is { Number: { } n } && double.IsFinite(n))
            {
                w.WriteElement(new Cell { CellValue = new CellValue(n) });
            }
            else if (cell is { } c && (c.Text ?? (c.Number is { } x ? x.ToString(CultureInfo.InvariantCulture) : null)) is { } text)
            {
                Text(text, null);
            }
            else
            {
                w.WriteElement(new Cell());
            }

            if (includeQuality)
            {
                if (cell is { } q)
                {
                    Text(q.Quality, null);
                }
                else
                {
                    w.WriteElement(new Cell());
                }
            }
        }

        w.WriteEndElement();
    }

    protected override void CloseOutput()
    {
        if (_writer is { } w)
        {
            _writer = null;
            try
            {
                w.WriteEndElement(); // SheetData
                w.WriteEndElement(); // Worksheet
            }
            catch (InvalidOperationException)
            {
                // Cabeçalho não chegou a ser escrito (erro antes da primeira linha): o arquivo parcial será removido.
            }
            finally
            {
                w.Dispose();
            }
        }

        _document?.Dispose();
        _document = null;
    }

    private void Text(string value, uint? style)
    {
        var cell = new Cell(new InlineString(new Text(SanitizeXml(value)) { Space = SpaceProcessingModeValues.Preserve })) { DataType = CellValues.InlineString };
        if (style is { } s)
        {
            cell.StyleIndex = s;
        }

        _writer!.WriteElement(cell);
    }

    /// <summary>Caracteres de controle não são válidos em XML; texto de equipamento pode trazê-los.</summary>
    private static string SanitizeXml(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 && ch is not '\t' and not '\n' and not '\r')
            {
                return string.Create(value.Length, value, static (span, v) =>
                {
                    for (var i = 0; i < v.Length; i++)
                    {
                        span[i] = v[i] < 0x20 && v[i] is not '\t' and not '\n' and not '\r' ? ' ' : v[i];
                    }
                });
            }
        }

        return value;
    }

    private static Stylesheet CreateStylesheet() => new(
        new NumberingFormats(new NumberingFormat { NumberFormatId = 164, FormatCode = "dd/mm/yyyy hh:mm:ss.000" }) { Count = 1 },
        new Fonts(new Font(), new Font(new Bold())) { Count = 2 },
        new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })) { Count = 2 },
        new Borders(new Border()) { Count = 1 },
        new CellFormats(
            new CellFormat(),
            new CellFormat { NumberFormatId = 164, ApplyNumberFormat = true },
            new CellFormat { FontId = 1, ApplyFont = true })
        { Count = 3 });
}
