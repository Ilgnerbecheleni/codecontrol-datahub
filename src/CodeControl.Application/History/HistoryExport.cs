using CodeControl.Contracts;

namespace CodeControl.Application.History;

// Exportação do histórico (seção 20). Regra de negócio aqui; os formatos de arquivo (CSV, XLSX) ficam na
// Infrastructure, atrás de IHistoryTableWriter. Em TS seria: o serviço recebe uma "porta" (interface) e não
// sabe se do outro lado tem um arquivo, um stream de rede ou um mock de teste.

/// <summary>Como juntar registros de variáveis diferentes na mesma linha.</summary>
public enum ExportAlignment
{
    /// <summary>Uma linha por horário exato: variáveis lidas no mesmo ciclo caem na mesma linha.</summary>
    Exact,

    /// <summary>Uma linha por intervalo fixo; em cada coluna vai o último valor gravado dentro do intervalo.</summary>
    Interval,
}

public enum ExportFormat
{
    Csv,
    Xlsx,
}

/// <summary>Uma coluna de valores: a variável e o cabeçalho que aparece no arquivo.</summary>
public sealed record ExportColumn(Guid VariableId, string Header, int Decimals, bool IsNumeric);

/// <summary>
/// Opções de alinhamento. <paramref name="KeepIncompleteRows"/> falso = só linhas em que todas as colunas têm valor.
/// Células sem leitura ficam vazias: nada é inventado nem repetido do valor anterior (seção 17).
/// </summary>
public sealed record ExportAlignmentOptions(ExportAlignment Alignment, long IntervalMs, bool KeepIncompleteRows)
{
    public static ExportAlignmentOptions Default { get; } = new(ExportAlignment.Exact, 1000, true);
}

/// <summary>Valor de uma célula: número (booleano = 0/1) ou texto, com a qualidade gravada.</summary>
public readonly record struct ExportCell(double? Number, string? Text, string Quality)
{
    public bool IsGood => string.Equals(Quality, "Good", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Linha alinhada: horário (unix ms, UTC) e uma célula por coluna (nula = sem leitura).</summary>
public sealed record ExportRow(long T, IReadOnlyList<ExportCell?> Cells)
{
    public DateTimeOffset Time => DateTimeOffset.FromUnixTimeMilliseconds(T);
}

/// <summary>
/// Junta registros brutos (em ordem de horário) em linhas. Funciona em fluxo: <see cref="Push"/> devolve as linhas
/// que já fecharam e <see cref="Flush"/> a última. Assim a exportação de milhões de registros não carrega tudo na memória.
/// </summary>
public sealed class HistoryRowAligner
{
    private readonly Dictionary<Guid, int> _index;
    private readonly ExportAlignmentOptions _options;
    private ExportCell?[]? _current;
    private long _currentKey;

    public HistoryRowAligner(IReadOnlyList<ExportColumn> columns, ExportAlignmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(options);
        if (columns.Count == 0)
        {
            throw new ArgumentException("Informe ao menos uma variável.", nameof(columns));
        }

        if (options.Alignment == ExportAlignment.Interval && options.IntervalMs <= 0)
        {
            throw new ArgumentException("O intervalo de alinhamento precisa ser maior que zero.", nameof(options));
        }

        _options = options;
        _index = new Dictionary<Guid, int>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            _index.TryAdd(columns[i].VariableId, i);
        }

        ColumnCount = columns.Count;
    }

    public int ColumnCount { get; }

    /// <summary>Linhas descartadas por estarem incompletas (quando a opção pede só linhas completas).</summary>
    public long DroppedIncomplete { get; private set; }

    /// <summary>Registros de variáveis que não estão nas colunas (ignorados).</summary>
    public long IgnoredRecords { get; private set; }

    /// <summary>Registros que caíram numa célula já preenchida do mesmo intervalo (o mais recente vence).</summary>
    public long ReplacedInInterval { get; private set; }

    public ExportRow? Push(HistoryRawRow record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!_index.TryGetValue(record.VariableId, out var column))
        {
            IgnoredRecords++;
            return null;
        }

        var key = KeyOf(record.T);
        ExportRow? closed = null;
        if (_current is not null && key != _currentKey)
        {
            if (key < _currentKey)
            {
                throw new InvalidOperationException("Os registros precisam chegar em ordem de horário.");
            }

            closed = Close();
        }

        if (_current is null)
        {
            _current = new ExportCell?[ColumnCount];
            _currentKey = key;
        }

        if (_current[column] is not null)
        {
            ReplacedInInterval++;
        }

        _current[column] = new ExportCell(record.Number, record.Text, record.Quality);
        return closed;
    }

    public ExportRow? Flush() => _current is null ? null : Close();

    private long KeyOf(long t) => _options.Alignment == ExportAlignment.Exact
        ? t
        : (long)Math.Floor(t / (double)_options.IntervalMs) * _options.IntervalMs;

    private ExportRow? Close()
    {
        var cells = _current!;
        _current = null;
        if (!_options.KeepIncompleteRows && Array.Exists(cells, c => c is null))
        {
            DroppedIncomplete++;
            return null;
        }

        return new ExportRow(_currentKey, cells);
    }
}

/// <summary>Porta de saída da exportação. A implementação grava num arquivo temporário e só o renomeia em <see cref="Complete"/>.</summary>
public interface IHistoryTableWriter : IDisposable
{
    void WriteHeader(IReadOnlyList<ExportColumn> columns, bool includeQuality);

    void WriteRow(ExportRow row, IReadOnlyList<ExportColumn> columns, bool includeQuality);

    /// <summary>Fecha o arquivo e o coloca no destino. Sem esta chamada (erro ou cancelamento), o arquivo parcial é removido.</summary>
    void Complete();
}

/// <summary>Opções de CSV: separador de campos e BOM UTF-8 (o Excel precisa do BOM para mostrar acentos).</summary>
public sealed record CsvOptions(char Separator = ';', bool Utf8Bom = true)
{
    /// <summary>Com vírgula como separador, os números usam ponto decimal; nos outros casos, a vírgula do pt-BR.</summary>
    public bool UsesInvariantNumbers => Separator == ',';
}

public interface IHistoryTableWriterFactory
{
    IHistoryTableWriter Create(ExportFormat format, string path, CsvOptions csv);
}

public sealed record HistoryExportRequest(
    IReadOnlyList<ExportColumn> Columns,
    DateTimeOffset From,
    DateTimeOffset To,
    ExportAlignmentOptions Alignment,
    ExportFormat Format,
    string FilePath,
    CsvOptions Csv,
    bool IncludeQuality,
    bool RoundToDecimals = false);

public sealed record HistoryExportProgress(long Records, long Rows);

public sealed record HistoryExportResult(bool Success, long Records, long Rows, long DroppedIncomplete, string? Error, bool Cancelled)
{
    /// <summary>Limite de linhas de uma planilha do Excel (1.048.576 menos o cabeçalho).</summary>
    public const long MaxXlsxRows = 1_048_575;
}

/// <summary>
/// Lê o histórico em páginas pelo motor, alinha e grava. Erros do motor ou do disco viram resultado com mensagem
/// (nunca um arquivo parcial no destino).
/// </summary>
public sealed class HistoryExportService(IStorageRuntime storage, IHistoryTableWriterFactory writers)
{
    public const int PageSize = 20_000;

    /// <summary>
    /// Arredonda para as casas decimais da variável (o que a tela mostra). Valores Float32 viram double com "ruído"
    /// (84,80000000000001); arredondar deixa o arquivo legível sem mudar o valor medido além da precisão configurada.
    /// </summary>
    public static ExportRow Round(ExportRow row, IReadOnlyList<ExportColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columns);
        var cells = new ExportCell?[row.Cells.Count];
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = row.Cells[i] is { Number: { } n } c && double.IsFinite(n) && i < columns.Count
                ? c with { Number = Math.Round(n, Math.Clamp(columns[i].Decimals, 0, 10), MidpointRounding.AwayFromZero) }
                : row.Cells[i];
        }

        return row with { Cells = cells };
    }

    public async Task<HistoryExportResult> ExportAsync(HistoryExportRequest request, IProgress<HistoryExportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Columns.Count == 0)
        {
            return new HistoryExportResult(false, 0, 0, 0, "Selecione ao menos uma variável.", false);
        }

        if (request.To <= request.From)
        {
            return new HistoryExportResult(false, 0, 0, 0, "O fim do período precisa ser depois do início.", false);
        }

        var aligner = new HistoryRowAligner(request.Columns, request.Alignment);
        var ids = request.Columns.Select(c => c.VariableId).Distinct().ToArray();
        long records = 0;
        long rows = 0;
        try
        {
            using var writer = writers.Create(request.Format, request.FilePath, request.Csv);
            writer.WriteHeader(request.Columns, request.IncludeQuality);
            var afterT = long.MinValue;
            var afterId = 0L;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await storage.ReadHistoryAsync(new HistoryRawRequest(ids, request.From, request.To, afterT, afterId, PageSize), ct).ConfigureAwait(false);
                if (page.Error is not null)
                {
                    return new HistoryExportResult(false, records, rows, aligner.DroppedIncomplete, page.Error, false);
                }

                foreach (var record in page.Rows)
                {
                    records++;
                    if (aligner.Push(record) is { } row && !Write(writer, row))
                    {
                        return TooManyRows();
                    }
                }

                progress?.Report(new HistoryExportProgress(records, rows));
                if (!page.HasMore || page.Rows.Count == 0)
                {
                    break;
                }

                afterT = page.LastT;
                afterId = page.LastRecordId;
            }

            if (aligner.Flush() is { } last && !Write(writer, last))
            {
                return TooManyRows();
            }

            writer.Complete();
            progress?.Report(new HistoryExportProgress(records, rows));
            return new HistoryExportResult(true, records, rows, aligner.DroppedIncomplete, null, false);
        }
        catch (OperationCanceledException)
        {
            return new HistoryExportResult(false, records, rows, aligner.DroppedIncomplete, "Exportação cancelada. Nenhum arquivo foi gravado.", true);
        }
        catch (IOException ex)
        {
            return new HistoryExportResult(false, records, rows, aligner.DroppedIncomplete, $"Não foi possível gravar o arquivo: {ex.Message}", false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new HistoryExportResult(false, records, rows, aligner.DroppedIncomplete, $"Sem permissão para gravar o arquivo: {ex.Message}", false);
        }

        bool Write(IHistoryTableWriter writer, ExportRow row)
        {
            if (request.Format == ExportFormat.Xlsx && rows >= HistoryExportResult.MaxXlsxRows)
            {
                return false;
            }

            writer.WriteRow(request.RoundToDecimals ? Round(row, request.Columns) : row, request.Columns, request.IncludeQuality);
            rows++;
            return true;
        }

        HistoryExportResult TooManyRows() => new(false, records, rows, aligner.DroppedIncomplete,
            $"O período tem mais de {HistoryExportResult.MaxXlsxRows:N0} linhas, o limite de uma planilha do Excel. Use CSV, um período menor ou alinhamento por intervalo.", false);
    }
}
