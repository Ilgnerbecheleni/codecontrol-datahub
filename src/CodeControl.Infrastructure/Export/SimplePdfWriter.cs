using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace CodeControl.Infrastructure.Export;

/// <summary>Conteúdo do relatório em PDF: título, linhas de descrição, imagem do gráfico (JPEG) e uma tabela.</summary>
public sealed record PdfReport(
    string Title,
    IReadOnlyList<string> Lines,
    byte[]? ChartJpeg,
    int ChartWidth,
    int ChartHeight,
    IReadOnlyList<string> TableHeaders,
    IReadOnlyList<IReadOnlyList<string>> TableRows,
    IReadOnlyList<double> ColumnWeights,
    string Footer,
    IReadOnlyList<PdfTable>? Sections = null);

/// <summary>Tabela extra com título, depois da tabela principal (ex.: médias por intervalo no relatório programado).</summary>
public sealed record PdfTable(string Title, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows, IReadOnlyList<double> ColumnWeights);

/// <summary>
/// Gerador mínimo de PDF 1.4 (A4 paisagem, Helvetica, imagem JPEG). Escrito no projeto para não depender de
/// bibliotecas de PDF com licença comercial restritiva (PDFsharp 6.5 passou para AGPL; QuestPDF é paga para
/// empresas maiores). Só cobre o que o relatório de histórico precisa: texto, uma imagem e uma tabela paginada.
/// Texto usa a codificação WinAnsi das fontes padrão do PDF, que cobre os acentos do português.
/// </summary>
public static class SimplePdfWriter
{
    private const double PageWidth = 842;
    private const double PageHeight = 595;
    private const double Margin = 36;
    private const double RowHeight = 15;
    private const double TableFont = 8.5;

    public static void Write(string path, PdfReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var full = Path.GetFullPath(path);
        var temp = full + ".parcial";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                Write(file, report);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public static void Write(Stream output, PdfReport report)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(report);
        var pages = Layout(report);
        var doc = new PdfObjects();

        // 1 catálogo, 2 páginas, 3 fonte normal, 4 fonte negrito, 5 imagem (opcional), depois página + conteúdo.
        var catalog = doc.Reserve();
        var pagesId = doc.Reserve();
        var font = doc.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"u8.ToArray());
        var bold = doc.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"u8.ToArray());
        int? image = null;
        if (report.ChartJpeg is { Length: > 0 } jpeg)
        {
            var header = Ascii($"<< /Type /XObject /Subtype /Image /Width {report.ChartWidth} /Height {report.ChartHeight} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
            image = doc.Add([.. header, .. jpeg, .. "\nendstream"u8.ToArray()]);
        }

        var kids = new List<int>();
        for (var i = 0; i < pages.Count; i++)
        {
            var content = Deflate(Encoding.Latin1.GetBytes(pages[i].Build(i + 1, pages.Count, report.Footer)));
            var contentId = doc.Add([.. Ascii($"<< /Length {content.Length} /Filter /FlateDecode >>\nstream\n"), .. content, .. "\nendstream"u8.ToArray()]);
            var xobject = image is { } img && pages[i].UsesImage ? $" /XObject << /Im1 {img} 0 R >>" : string.Empty;
            var pageId = doc.Add(Ascii(
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {Num(PageWidth)} {Num(PageHeight)}] " +
                $"/Resources << /Font << /F1 {font} 0 R /F2 {bold} 0 R >>{xobject} >> /Contents {contentId} 0 R >>"));
            kids.Add(pageId);
        }

        doc.Set(pagesId, Ascii($"<< /Type /Pages /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>"));
        doc.Set(catalog, Ascii($"<< /Type /Catalog /Pages {pagesId} 0 R >>"));
        var info = doc.Add(Ascii($"<< /Title {Literal(report.Title)} /Producer (CodeControl DataHub) /CreationDate (D:{DateTime.UtcNow:yyyyMMddHHmmss}Z) >>"));
        doc.WriteTo(output, catalog, info);
    }

    private static List<PdfPage> Layout(PdfReport report)
    {
        var pages = new List<PdfPage>();
        var page = new PdfPage();
        pages.Add(page);
        var y = PageHeight - Margin - 16;
        page.Text(Margin, y, 16, bold: true, report.Title);
        y -= 20;
        foreach (var line in report.Lines)
        {
            page.Text(Margin, y, 9.5, bold: false, line);
            y -= 13;
        }

        y -= 6;
        if (report.ChartJpeg is { Length: > 0 } && report.ChartWidth > 0 && report.ChartHeight > 0)
        {
            var maxW = PageWidth - (2 * Margin);
            var maxH = Math.Min(330, y - Margin - 60);
            var scale = Math.Min(maxW / report.ChartWidth, maxH / report.ChartHeight);
            var w = report.ChartWidth * scale;
            var h = report.ChartHeight * scale;
            page.Image(Margin, y - h, w, h);
            y -= h + 14;
        }

        if (report.TableHeaders.Count > 0)
        {
            Table(report.TableHeaders, report.TableRows, report.ColumnWeights);
        }

        foreach (var section in report.Sections ?? [])
        {
            if (section.Headers.Count == 0)
            {
                continue;
            }

            y -= 10;
            if (y < Margin + 60)
            {
                NewPage();
            }

            page.Text(Margin, y, 11, bold: true, section.Title);
            y -= 18;
            Table(section.Headers, section.Rows, section.ColumnWeights);
        }

        return pages;

        void NewPage()
        {
            page = new PdfPage();
            pages.Add(page);
            y = PageHeight - Margin - 12;
        }

        void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows, IReadOnlyList<double> weights)
        {
            var widths = ColumnWidths(headers.Count, weights);
            page.TableRow(Margin, y, widths, headers, header: true);
            y -= RowHeight;
            foreach (var row in rows)
            {
                if (y < Margin + 24)
                {
                    NewPage();
                    page.TableRow(Margin, y, widths, headers, header: true);
                    y -= RowHeight;
                }

                page.TableRow(Margin, y, widths, row, header: false);
                y -= RowHeight;
            }
        }
    }

    private static double[] ColumnWidths(int count, IReadOnlyList<double> columnWeights)
    {
        var weights = Enumerable.Range(0, count).Select(i => i < columnWeights.Count && columnWeights[i] > 0 ? columnWeights[i] : 1).ToArray();
        var total = weights.Sum();
        var available = PageWidth - (2 * Margin);
        return weights.Select(w => available * w / total).ToArray();
    }

    private static byte[] Deflate(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var z = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return buffer.ToArray();
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    internal static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Texto como string literal do PDF em WinAnsi; parênteses e barra invertida escapados.</summary>
    public static string Literal(string text)
    {
        var sb = new StringBuilder(text.Length + 2).Append('(');
        foreach (var ch in text)
        {
            var b = WinAnsi(ch);
            switch (b)
            {
                case (byte)'(' or (byte)')' or (byte)'\\':
                    sb.Append('\\').Append((char)b);
                    break;
                case < 0x20 or >= 0x7F:
                    sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
                    break;
                default:
                    sb.Append((char)b);
                    break;
            }
        }

        return sb.Append(')').ToString();
    }

    /// <summary>Unicode → WinAnsi (cp1252). Latin-1 (acentos) é igual; alguns símbolos ficam em 0x80–0x9F.</summary>
    internal static byte WinAnsi(char ch) => ch switch
    {
        >= ' ' and <= '~' => (byte)ch,
        >= '\u00A0' and <= '\u00FF' => (byte)ch,
        '\u20AC' => 0x80,
        '\u2026' => 0x85,
        '\u2022' => 0x95,
        '\u2013' => 0x96,
        '\u2014' => 0x97,
        '\u2018' => 0x91,
        '\u2019' => 0x92,
        '\u201C' => 0x93,
        '\u201D' => 0x94,
        _ => (byte)'?',
    };

    /// <summary>Largura aproximada do texto em Helvetica (média por classe de caractere), para cortar células longas.</summary>
    internal static double ApproxWidth(string text, double size)
    {
        double units = 0;
        foreach (var ch in text)
        {
            units += ch switch
            {
                'i' or 'j' or 'l' or '.' or ',' or ':' or ';' or '\'' or '|' or '!' or 'í' or 'ì' => 0.24,
                'f' or 't' or 'r' or '(' or ')' or '/' or ' ' or '-' or 'I' => 0.32,
                'm' or 'w' or 'M' or 'W' => 0.85,
                >= 'A' and <= 'Z' => 0.68,
                >= '0' and <= '9' => 0.556,
                _ => 0.54,
            };
        }

        return units * size;
    }

    internal static string Fit(string text, double size, double width)
    {
        if (ApproxWidth(text, size) <= width)
        {
            return text;
        }

        var cut = text;
        while (cut.Length > 1 && ApproxWidth(cut + "…", size) > width)
        {
            cut = cut[..^1];
        }

        return cut + "…";
    }

    private sealed class PdfPage
    {
        private readonly StringBuilder _ops = new();

        public bool UsesImage { get; private set; }

        public void Text(double x, double y, double size, bool bold, string text) =>
            _ops.Append(CultureInfo.InvariantCulture, $"BT /{(bold ? "F2" : "F1")} {Num(size)} Tf {Num(x)} {Num(y)} Td {Literal(text)} Tj ET\n");

        public void Image(double x, double y, double w, double h)
        {
            UsesImage = true;
            _ops.Append(CultureInfo.InvariantCulture, $"q {Num(w)} 0 0 {Num(h)} {Num(x)} {Num(y)} cm /Im1 Do Q\n");
            _ops.Append(CultureInfo.InvariantCulture, $"0.8 G 0.5 w {Num(x)} {Num(y)} {Num(w)} {Num(h)} re S 0 G\n");
        }

        public void TableRow(double x, double y, double[] widths, IReadOnlyList<string> cells, bool header)
        {
            var total = widths.Sum();
            if (header)
            {
                _ops.Append(CultureInfo.InvariantCulture, $"0.92 g {Num(x)} {Num(y - 4)} {Num(total)} {Num(RowHeight)} re f 0 g\n");
            }
            else
            {
                _ops.Append(CultureInfo.InvariantCulture, $"0.85 G 0.4 w {Num(x)} {Num(y - 4)} m {Num(x + total)} {Num(y - 4)} l S 0 G\n");
            }

            var cx = x;
            for (var i = 0; i < widths.Length; i++)
            {
                var value = i < cells.Count ? cells[i] : string.Empty;
                Text(cx + 3, y, TableFont, header, Fit(value, TableFont, widths[i] - 6));
                cx += widths[i];
            }
        }

        public string Build(int number, int total, string footer)
        {
            var sb = new StringBuilder(_ops.ToString());
            sb.Append(CultureInfo.InvariantCulture, $"0.45 g BT /F1 8 Tf {Num(Margin)} {Num(Margin - 18)} Td {Literal(footer)} Tj ET\n");
            var pageText = $"Página {number} de {total}";
            sb.Append(CultureInfo.InvariantCulture, $"BT /F1 8 Tf {Num(PageWidth - Margin - ApproxWidth(pageText, 8))} {Num(Margin - 18)} Td {Literal(pageText)} Tj ET 0 g\n");
            return sb.ToString();
        }
    }

    /// <summary>Objetos numerados e a tabela xref com o deslocamento em bytes de cada um.</summary>
    private sealed class PdfObjects
    {
        private readonly List<byte[]?> _objects = [];

        public int Reserve()
        {
            _objects.Add(null);
            return _objects.Count;
        }

        public int Add(byte[] body)
        {
            _objects.Add(body);
            return _objects.Count;
        }

        public void Set(int id, byte[] body) => _objects[id - 1] = body;

        public void WriteTo(Stream output, int root, int info)
        {
            var offsets = new long[_objects.Count];
            long position = 0;
            void Put(byte[] bytes)
            {
                output.Write(bytes);
                position += bytes.Length;
            }

            Put("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n"u8.ToArray());
            for (var i = 0; i < _objects.Count; i++)
            {
                offsets[i] = position;
                Put(Ascii($"{i + 1} 0 obj\n"));
                Put(_objects[i] ?? throw new InvalidOperationException($"Objeto PDF {i + 1} reservado e não preenchido."));
                Put("\nendobj\n"u8.ToArray());
            }

            var xref = position;
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets)
            {
                sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            }

            sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {_objects.Count + 1} /Root {root} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            Put(Ascii(sb.ToString()));
        }
    }
}
