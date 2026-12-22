using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Threading;
using CodeControl.Application.Configuration;
using CodeControl.Application.Devices;
using CodeControl.Application.History;
using CodeControl.Application.Security;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Services;
using CodeControl.Infrastructure.Export;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.History;

public enum HistoryChartKind
{
    Line,
    Area,
    Bars,
    Step,
}

public sealed record PeriodOption(string Key, string Text, TimeSpan? Span);

/// <summary>Variável na lista de seleção. Marcada = entra na próxima consulta.</summary>
public sealed partial class HistoryVariableOption(Variable variable, string device) : ObservableObject
{
    public Guid Id { get; } = variable.Id;

    public Guid DeviceId { get; } = variable.DeviceId;

    public string Name { get; } = variable.Name;

    public string Device { get; } = device;

    public string? Unit { get; } = variable.Unit;

    public bool StoresHistory { get; } = variable.StoreHistory;

    public string Detail => StoresHistory
        ? $"{Device} · {variable.DataType}{(string.IsNullOrWhiteSpace(Unit) ? string.Empty : $" · {Unit}")}"
        : $"{Device} · sem gravação de histórico";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Série desenhada: dados do motor + cor e visibilidade escolhidas na legenda.</summary>
public sealed partial class HistorySeriesItem : ObservableObject
{
    public HistorySeriesItem(HistorySeries series, string color)
    {
        Series = series;
        _color = color;
        Xs = series.Points.Select(p => ToOADate(p.T)).ToArray();
    }

    public HistorySeries Series { get; }

    /// <summary>Horários no eixo do gráfico (data OLE em hora local), na mesma ordem de <see cref="HistorySeries.Points"/>.</summary>
    public double[] Xs { get; }

    public string Title => $"{Series.Device}.{Series.Name}";

    public string UnitText => string.IsNullOrWhiteSpace(Series.Unit) ? (Series.IsDigital ? "digital" : "—") : Series.Unit!;

    public string AxisKey => Series.IsDigital ? "\u0001digital" : (Series.Unit ?? string.Empty).Trim();

    [ObservableProperty]
    private string _color;

    [ObservableProperty]
    private bool _isVisible = true;

    public bool HasData => Series.Points.Count > 0;

    // ---------- Estatísticas (seção 20) ----------

    public string Count => Series.Statistics.Count.ToString("N0", CultureInfo.CurrentCulture);

    public string Min => Value(Series.Statistics.Min);

    public string Max => Value(Series.Statistics.Max);

    public string Avg => Value(Series.Statistics.Avg);

    public string StdDev => Value(Series.Statistics.StdDev);

    public string Last => Series.Statistics.LastText ?? Value(Series.Statistics.Last);

    public string LastTime => Series.Statistics.LastTime is { } t ? t.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.CurrentCulture) : "—";

    public string OnTime => Series.Statistics.OnTimeMs is { } ms ? HistoryViewModel.FormatDuration(TimeSpan.FromMilliseconds(ms)) : "—";

    public string Activations => Series.Statistics.Activations is { } a ? a.ToString("N0", CultureInfo.CurrentCulture) : "—";

    public string Bad => Series.Statistics.BadCount.ToString("N0", CultureInfo.CurrentCulture);

    public string Value(double? v) => v is { } x ? FormatValue(x) : "—";

    public string FormatValue(double x)
    {
        if (Series.IsDigital)
        {
            return x >= 0.5 ? "1" : "0";
        }

        var text = x.ToString("N" + Math.Clamp(Series.Decimals, 0, 6), CultureInfo.CurrentCulture);
        return string.IsNullOrWhiteSpace(Series.Unit) ? text : $"{text} {Series.Unit}";
    }

    public static double ToOADate(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().DateTime.ToOADate();
}

/// <summary>
/// Históricos (seção 20): seleção de variáveis e período, gráfico (desenhado pela view com ScottPlot), tabela,
/// estatísticas e exportação. Os dados vêm do motor (IStorageRuntime), que lê o history.db; a interface não fala com
/// equipamentos.
/// </summary>
public sealed partial class HistoryViewModel : DocumentViewModel, IDisposable
{
    public const int MaxSeries = 12;
    public const int TableRowLimit = 2000;

    private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;

    private static readonly string[] Palette =
        ["#2684FF", "#22C55E", "#F59E0B", "#EF4444", "#A855F7", "#14B8A6", "#EC4899", "#84CC16", "#F97316", "#38BDF8"];

    private readonly IStorageRuntime _storage;
    private readonly DeviceService _devices;
    private readonly VariableService _variables;
    private readonly HistoryExportService _export;
    private readonly IDialogService _dialogs;
    private readonly IUserSession _session;
    private readonly CatalogRefresh _refresh;
    private readonly DispatcherTimer _follow;
    private CancellationTokenSource? _exportCts;
    private bool _querying;

    public HistoryViewModel(
        IStorageRuntime storage, DeviceService devices, VariableService variables, HistoryExportService export,
        IDialogService dialogs, IUserSession session, IConfigurationChangeNotifier notifier)
        : base("history", "Históricos", "\uE81C")
    {
        _storage = storage;
        _devices = devices;
        _variables = variables;
        _export = export;
        _dialogs = dialogs;
        _session = session;
        _refresh = new CatalogRefresh(notifier, ReloadVariablesAsync);
        VariablesView = CollectionViewSource.GetDefaultView(Variables);
        VariablesView.Filter = o => o is HistoryVariableOption v && MatchesFilter(v);
        VariablesView.SortDescriptions.Add(new SortDescription(nameof(HistoryVariableOption.Device), ListSortDirection.Ascending));
        VariablesView.SortDescriptions.Add(new SortDescription(nameof(HistoryVariableOption.Name), ListSortDirection.Ascending));
        _selectedPeriod = Periods[2];
        _selectedAggregation = Aggregations[0];
        _selectedChartKind = ChartKinds[0];
        _selectedSeparator = Separators[0];
        _selectedAlignment = Alignments[1];
        var now = DateTime.Now;
        _customFromDate = now.AddHours(-1).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        _customFromTime = now.AddHours(-1).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _customToDate = now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        _customToTime = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _follow.Tick += async (_, _) => await FollowTickAsync();
    }

    /// <summary>A view desenha de novo quando os dados, as cores ou o tipo de gráfico mudam.</summary>
    public event EventHandler? ChartInvalidated;

    /// <summary>A view volta ao zoom completo (botão "Ajustar").</summary>
    public event EventHandler? ZoomResetRequested;

    /// <summary>Renderiza o gráfico atual (com o zoom da tela) como imagem: largura, altura, JPEG? → bytes. Fornecido pela view.</summary>
    public Func<int, int, bool, byte[]>? RenderChartImage { get; set; }

    public ObservableCollection<HistoryVariableOption> Variables { get; } = [];

    public ICollectionView VariablesView { get; }

    public ObservableCollection<Option<Guid?>> DeviceFilters { get; } = [];

    public ObservableCollection<HistorySeriesItem> SeriesItems { get; } = [];

    public IReadOnlyList<PeriodOption> Periods { get; } =
    [
        new("5m", "5 min", TimeSpan.FromMinutes(5)),
        new("15m", "15 min", TimeSpan.FromMinutes(15)),
        new("1h", "1 h", TimeSpan.FromHours(1)),
        new("6h", "6 h", TimeSpan.FromHours(6)),
        new("24h", "24 h", TimeSpan.FromHours(24)),
        new("7d", "7 dias", TimeSpan.FromDays(7)),
        new("30d", "30 dias", TimeSpan.FromDays(30)),
        new("custom", "Personalizado", null),
    ];

    public IReadOnlyList<Option<long?>> Aggregations { get; } =
    [
        new(null, "Automático"),
        new(0, "Sem agregação (registros brutos)"),
        new(1_000, "1 segundo"),
        new(10_000, "10 segundos"),
        new(60_000, "1 minuto"),
        new(300_000, "5 minutos"),
        new(900_000, "15 minutos"),
        new(3_600_000, "1 hora"),
        new(86_400_000, "1 dia"),
    ];

    public IReadOnlyList<Option<HistoryChartKind>> ChartKinds { get; } =
    [
        new(HistoryChartKind.Line, "Linha"),
        new(HistoryChartKind.Area, "Área"),
        new(HistoryChartKind.Bars, "Barras"),
        new(HistoryChartKind.Step, "Degrau (digital)"),
    ];

    public IReadOnlyList<Option<char>> Separators { get; } =
    [
        new(';', "Ponto e vírgula ( ; ) – decimal com vírgula"),
        new(',', "Vírgula ( , ) – decimal com ponto"),
        new('\t', "Tabulação – decimal com vírgula"),
    ];

    public IReadOnlyList<Option<ExportAlignment>> Alignments { get; } =
    [
        new(ExportAlignment.Exact, "Horário exato (uma linha por leitura)"),
        new(ExportAlignment.Interval, "Por intervalo (último valor de cada intervalo)"),
    ];

    // ---------- Filtros ----------

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private Option<Guid?>? _selectedDeviceFilter;

    [ObservableProperty]
    private string _selectionText = "Nenhuma variável selecionada";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomPeriod), nameof(CanFollow))]
    private PeriodOption _selectedPeriod;

    public bool IsCustomPeriod => SelectedPeriod.Span is null;

    public bool CanFollow => !IsCustomPeriod;

    [ObservableProperty]
    private string _customFromDate;

    [ObservableProperty]
    private string _customFromTime;

    [ObservableProperty]
    private string _customToDate;

    [ObservableProperty]
    private string _customToTime;

    [ObservableProperty]
    private Option<long?> _selectedAggregation;

    [ObservableProperty]
    private Option<HistoryChartKind> _selectedChartKind;

    [ObservableProperty]
    private bool _separateAxes = true;

    [ObservableProperty]
    private bool _showMinMax = true;

    [ObservableProperty]
    private bool _followLive;

    // ---------- Resultado ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private HistoryResult? _result;

    public bool HasResult => Result is { Series.Count: > 0 };

    public bool ShowEmptyState => !HasResult;

    [ObservableProperty]
    private string _emptyText = "Selecione uma ou mais variáveis à esquerda, escolha o período e clique em Consultar.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterText))]
    private string _resultSummary = string.Empty;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterText))]
    private string _cursorText = string.Empty;

    /// <summary>Rodapé do gráfico: valores no cursor quando o mouse está sobre ele; senão, o resumo da consulta.</summary>
    public string FooterText => CursorText.Length > 0 ? CursorText : ResultSummary;

    [ObservableProperty]
    private bool _showExportOptions;

    [ObservableProperty]
    private bool _showChart = true;

    [ObservableProperty]
    private bool _showTable;

    [ObservableProperty]
    private bool _showStatistics;

    [ObservableProperty]
    private DataView? _table;

    [ObservableProperty]
    private string _tableNote = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(QueryCommand), nameof(ExportCsvCommand), nameof(ExportXlsxCommand), nameof(ExportPngCommand), nameof(ExportPdfCommand))]
    private bool _isWorking;

    public bool IsIdle => !IsWorking;

    // ---------- Exportação ----------

    [ObservableProperty]
    private Option<char> _selectedSeparator;

    [ObservableProperty]
    private bool _utf8Bom = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesIntervalAlignment))]
    private Option<ExportAlignment> _selectedAlignment;

    public bool UsesIntervalAlignment => SelectedAlignment.Value == ExportAlignment.Interval;

    [ObservableProperty]
    private string _alignmentSeconds = "1";

    [ObservableProperty]
    private bool _keepIncompleteRows = true;

    [ObservableProperty]
    private bool _includeQuality;

    [ObservableProperty]
    private bool _roundToDecimals = true;

    [ObservableProperty]
    private string? _exportResult;

    [ObservableProperty]
    private bool? _exportSuccess;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelExportCommand))]
    private bool _isExporting;

    [ObservableProperty]
    private string _exportProgress = string.Empty;

    protected override async Task LoadAsync() => await ReloadVariablesAsync();

    public override void Close()
    {
        _follow.Stop();
        _exportCts?.Cancel();
    }

    public void Dispose()
    {
        _follow.Stop();
        _refresh.Dispose();
        _exportCts?.Dispose();
    }

    partial void OnSearchTextChanged(string value) => VariablesView.Refresh();

    partial void OnSelectedDeviceFilterChanged(Option<Guid?>? value) => VariablesView.Refresh();

    partial void OnSelectedChartKindChanged(Option<HistoryChartKind> value) => ChartInvalidated?.Invoke(this, EventArgs.Empty);

    partial void OnSeparateAxesChanged(bool value) => ChartInvalidated?.Invoke(this, EventArgs.Empty);

    partial void OnShowMinMaxChanged(bool value) => ChartInvalidated?.Invoke(this, EventArgs.Empty);

    partial void OnFollowLiveChanged(bool value)
    {
        if (value)
        {
            _follow.Start();
        }
        else
        {
            _follow.Stop();
        }
    }

    partial void OnSelectedPeriodChanged(PeriodOption value)
    {
        if (value.Span is null)
        {
            FollowLive = false;
        }
    }

    [RelayCommand]
    private void ShowSection(string section)
    {
        ShowChart = section == "chart";
        ShowTable = section == "table";
        ShowStatistics = section == "stats";
    }

    [RelayCommand]
    private void SelectPeriod(PeriodOption period) => SelectedPeriod = period;

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var v in Variables)
        {
            v.IsSelected = false;
        }
    }

    [RelayCommand]
    private void DismissExportResult() => ExportResult = null;

    [RelayCommand]
    private void ResetZoom() => ZoomResetRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void CycleColor(HistorySeriesItem item)
    {
        var index = Array.IndexOf(Palette, item.Color);
        item.Color = Palette[(index + 1) % Palette.Length];
        ChartInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<HistoryVariableOption> SelectedVariables => Variables.Where(v => v.IsSelected).ToList();

    private bool MatchesFilter(HistoryVariableOption v)
    {
        if (SelectedDeviceFilter?.Value is { } device && v.DeviceId != device)
        {
            return false;
        }

        var search = SearchText.Trim();
        return search.Length == 0
            || v.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
            || v.Device.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private async Task ReloadVariablesAsync()
    {
        var devices = await _devices.ListAsync();
        var variables = await _variables.ListAsync();
        var names = devices.ToDictionary(d => d.Id, d => d.Name);
        var selected = Variables.Where(v => v.IsSelected).Select(v => v.Id).ToHashSet();
        foreach (var old in Variables)
        {
            old.PropertyChanged -= OnVariablePropertyChanged;
        }

        Variables.Clear();
        foreach (var variable in variables)
        {
            var option = new HistoryVariableOption(variable, names.GetValueOrDefault(variable.DeviceId, "—")) { IsSelected = selected.Contains(variable.Id) };
            option.PropertyChanged += OnVariablePropertyChanged;
            Variables.Add(option);
        }

        var current = SelectedDeviceFilter?.Value;
        DeviceFilters.Clear();
        DeviceFilters.Add(new Option<Guid?>(null, "Todos os dispositivos"));
        foreach (var device in devices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            DeviceFilters.Add(new Option<Guid?>(device.Id, device.Name));
        }

        SelectedDeviceFilter = DeviceFilters.FirstOrDefault(d => d.Value == current) ?? DeviceFilters[0];
        UpdateSelectionText();
    }

    private void OnVariablePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HistoryVariableOption.IsSelected))
        {
            UpdateSelectionText();
        }
    }

    private void UpdateSelectionText()
    {
        var count = Variables.Count(v => v.IsSelected);
        SelectionText = count switch
        {
            0 => "Nenhuma variável selecionada",
            1 => "1 variável selecionada",
            _ => $"{count} variáveis selecionadas",
        };
        if (count > MaxSeries)
        {
            SelectionText += $" (máximo {MaxSeries} por consulta)";
        }
    }

    /// <summary>Período da consulta: rápido (até agora) ou personalizado. Mensagem de erro em vez de exceção.</summary>
    public bool TryGetPeriod(out DateTimeOffset from, out DateTimeOffset to, out string? error)
    {
        error = null;
        if (SelectedPeriod.Span is { } span)
        {
            to = DateTimeOffset.Now;
            from = to - span;
            return true;
        }

        from = to = default;
        if (!TryCombine(CustomFromDate, CustomFromTime, out var f) || !TryCombine(CustomToDate, CustomToTime, out var t))
        {
            error = "Informe data (dd/mm/aaaa) e hora (HH:mm ou HH:mm:ss) válidas no início e no fim.";
            return false;
        }

        if (t <= f)
        {
            error = "O fim do período precisa ser depois do início.";
            return false;
        }

        from = new DateTimeOffset(f);
        to = new DateTimeOffset(t);
        return true;
    }

    private static bool TryCombine(string? dateText, string? time, out DateTime value)
    {
        value = default;
        string[] dates = ["dd/MM/yyyy", "d/M/yyyy", "dd/MM/yy"];
        if (!DateTime.TryParseExact((dateText ?? string.Empty).Trim(), dates, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return false;
        }

        string[] formats = ["HH:mm:ss", "HH:mm", "H:mm", "H:mm:ss"];
        if (!DateTime.TryParseExact((time ?? string.Empty).Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
        {
            return false;
        }

        value = DateTime.SpecifyKind(d.Date + t.TimeOfDay, DateTimeKind.Local);
        return true;
    }

    private bool CanRun() => !IsWorking;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task QueryAsync() => await RunQueryAsync(resetZoom: true);

    private async Task FollowTickAsync()
    {
        if (!FollowLive || _querying || IsExporting || SelectedPeriod.Span is null || SelectedVariables.Count == 0)
        {
            return;
        }

        await RunQueryAsync(resetZoom: true, quiet: true);
    }

    private async Task RunQueryAsync(bool resetZoom, bool quiet = false)
    {
        var selected = SelectedVariables;
        if (selected.Count == 0)
        {
            ErrorText = "Selecione ao menos uma variável.";
            return;
        }

        if (selected.Count > MaxSeries)
        {
            ErrorText = $"Selecione no máximo {MaxSeries} variáveis por consulta (há {selected.Count}). Gráficos com mais séries ficam ilegíveis.";
            return;
        }

        if (!TryGetPeriod(out var from, out var to, out var periodError))
        {
            ErrorText = periodError;
            return;
        }

        _querying = true;
        if (!quiet)
        {
            IsWorking = true;
        }

        ErrorText = null;
        var watch = Stopwatch.StartNew();
        try
        {
            var ids = selected.Select(v => v.Id).ToList();
            var result = await _storage.QueryHistoryAsync(new HistoryQuery(ids, from, to, SelectedAggregation.Value, 2000));
            if (result.Error is not null)
            {
                ErrorText = result.Error;
                return;
            }

            var previousColors = SeriesItems.ToDictionary(s => s.Series.VariableId, s => (s.Color, s.IsVisible));
            SeriesItems.Clear();
            var order = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            foreach (var series in result.Series.OrderBy(s => order.GetValueOrDefault(s.VariableId, int.MaxValue)))
            {
                var item = new HistorySeriesItem(series, Palette[SeriesItems.Count % Palette.Length]);
                if (previousColors.TryGetValue(series.VariableId, out var previous))
                {
                    item.Color = previous.Color;
                    item.IsVisible = previous.IsVisible;
                }

                item.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(HistorySeriesItem.IsVisible))
                    {
                        ChartInvalidated?.Invoke(this, EventArgs.Empty);
                    }
                };
                SeriesItems.Add(item);
            }

            Result = result;
            var records = result.Series.Sum(s => s.Statistics.Count);
            var points = result.Series.Sum(s => s.Points.Count);
            var bucket = result.BucketMs > 0 ? $"agregado em intervalos de {FormatDuration(TimeSpan.FromMilliseconds(result.BucketMs))} (média, com faixa mínimo–máximo)" : "registros brutos, sem agregação";
            ResultSummary = $"{from.ToLocalTime():dd/MM/yyyy HH:mm:ss} até {to.ToLocalTime():dd/MM/yyyy HH:mm:ss} · {records:N0} registro(s) · {points:N0} ponto(s) no gráfico · {bucket} · {watch.ElapsedMilliseconds} ms";
            EmptyText = records == 0
                ? "Nenhum registro no período. Confira se as variáveis têm \"Gravar histórico\" ligado e se o período está correto."
                : EmptyText;
            if (records == 0)
            {
                SeriesItems.Clear();
                Result = result with { Series = [] };
            }

            CursorText = string.Empty;
            ChartInvalidated?.Invoke(this, EventArgs.Empty);
            if (resetZoom)
            {
                ZoomResetRequested?.Invoke(this, EventArgs.Empty);
            }

            await LoadTableAsync(ids, from, to);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            ErrorText = $"Não foi possível consultar o histórico: {ex.Message}";
        }
        finally
        {
            _querying = false;
            IsWorking = false;
        }
    }

    /// <summary>Tabela: as primeiras linhas do período, alinhadas por horário exato (mesma regra da exportação).</summary>
    private async Task LoadTableAsync(List<Guid> ids, DateTimeOffset from, DateTimeOffset to)
    {
        var columns = Columns();
        // Nomes técnicos (c0, c1…) nas colunas: "/", "." e parênteses dos cabeçalhos quebrariam o caminho do binding
        // da grade. O texto exibido vai em Caption (a view usa no cabeçalho).
        var table = new DataTable { Locale = Culture };
        table.Columns.Add(new DataColumn("c0", typeof(string)) { Caption = "Data/hora" });
        for (var i = 0; i < columns.Count; i++)
        {
            table.Columns.Add(new DataColumn($"c{i + 1}", typeof(string)) { Caption = columns[i].Header });
        }

        var aligner = new HistoryRowAligner(columns, TableAlignment());
        var page = await _storage.ReadHistoryAsync(new HistoryRawRequest(ids, from, to, Limit: TableRowLimit * Math.Max(1, ids.Count)));
        if (page.Error is not null)
        {
            TableNote = page.Error;
            Table = table.DefaultView;
            return;
        }

        var items = columns.Select(c => SeriesItems.FirstOrDefault(s => s.Series.VariableId == c.VariableId)).ToArray();
        void Add(ExportRow row)
        {
            var values = new object[columns.Count + 1];
            values[0] = row.Time.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss.fff", Culture);
            for (var i = 0; i < columns.Count; i++)
            {
                values[i + 1] = row.Cells[i] is { } cell
                    ? (cell.Text ?? (cell.Number is { } n ? items[i]?.FormatValue(n) ?? n.ToString(Culture) : string.Empty)) + (cell.IsGood ? string.Empty : $" ({cell.Quality})")
                    : string.Empty;
            }

            table.Rows.Add(values);
        }

        foreach (var record in page.Rows)
        {
            if (table.Rows.Count >= TableRowLimit)
            {
                break;
            }

            if (aligner.Push(record) is { } row)
            {
                Add(row);
            }
        }

        if (table.Rows.Count < TableRowLimit && !page.HasMore && aligner.Flush() is { } last)
        {
            Add(last);
        }

        TableNote = page.HasMore || table.Rows.Count >= TableRowLimit
            ? $"Mostrando as primeiras {table.Rows.Count:N0} linhas do período ({AlignmentText()}). Para ver todas, exporte em CSV ou XLSX. Células vazias = sem leitura."
            : $"{table.Rows.Count:N0} linha(s) ({AlignmentText()}). Células vazias = sem leitura (nenhum valor é inventado).";
        Table = table.DefaultView;
    }

    private string AlignmentText() => TableAlignment() is { Alignment: ExportAlignment.Interval } a
        ? $"último valor de cada intervalo de {FormatDuration(TimeSpan.FromMilliseconds(a.IntervalMs))}"
        : "uma linha por horário exato de leitura";

    /// <summary>A tabela usa o mesmo alinhamento escolhido para a exportação (intervalo inválido = horário exato).</summary>
    private ExportAlignmentOptions TableAlignment() =>
        UsesIntervalAlignment && int.TryParse(AlignmentSeconds, NumberStyles.Integer, Culture, out var seconds) && seconds is >= 1 and <= 86_400
            ? new ExportAlignmentOptions(ExportAlignment.Interval, seconds * 1000L, true)
            : ExportAlignmentOptions.Default;

    private List<ExportColumn> Columns()
    {
        var byId = SeriesItems.ToDictionary(s => s.Series.VariableId);
        return SelectedVariables.Select(v =>
        {
            var unit = byId.TryGetValue(v.Id, out var s) ? s.Series.Unit : v.Unit;
            var header = string.IsNullOrWhiteSpace(unit) ? $"{v.Device}.{v.Name}" : $"{v.Device}.{v.Name} ({unit})";
            return new ExportColumn(v.Id, header, s?.Series.Decimals ?? 2, s?.Series.IsNumeric ?? true);
        }).ToList();
    }

    /// <summary>Cursor do gráfico: valor de cada série visível no horário mais próximo (nunca interpolado).</summary>
    public void UpdateCursor(double oaDate)
    {
        if (!HasResult || double.IsNaN(oaDate))
        {
            CursorText = string.Empty;
            return;
        }

        var time = DateTime.FromOADate(oaDate);
        var parts = new List<string> { time.ToString("dd/MM/yyyy HH:mm:ss", Culture) };
        foreach (var item in SeriesItems.Where(s => s.IsVisible && s.HasData))
        {
            var index = Array.BinarySearch(item.Xs, oaDate);
            if (index < 0)
            {
                index = ~index;
                if (index >= item.Xs.Length || (index > 0 && oaDate - item.Xs[index - 1] < item.Xs[index] - oaDate))
                {
                    index--;
                }
            }

            index = Math.Clamp(index, 0, item.Xs.Length - 1);
            var p = item.Series.Points[index];
            var value = item.FormatValue(p.Avg);
            if (p.Count > 1 && !item.Series.IsDigital)
            {
                value += $" (mín {item.FormatValue(p.Min)}, máx {item.FormatValue(p.Max)})";
            }

            parts.Add($"{item.Series.Name}: {value}");
        }

        CursorText = string.Join("   ·   ", parts);
    }

    // ---------- Exportação ----------

    private bool CanExport() => !IsWorking && HasResult;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportCsvAsync() => ExportTableAsync(ExportFormat.Csv);

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportXlsxAsync() => ExportTableAsync(ExportFormat.Xlsx);

    private string SuggestedName(string extension) => $"historico-{DateTime.Now:yyyyMMdd-HHmmss}.{extension}";

    private async Task ExportTableAsync(ExportFormat format)
    {
        var (ext, filter) = format == ExportFormat.Csv ? ("csv", "CSV (*.csv)|*.csv") : ("xlsx", "Planilha do Excel (*.xlsx)|*.xlsx");
        var path = _dialogs.SaveFile("Exportar histórico", filter, SuggestedName(ext));
        if (path is null)
        {
            return;
        }

        await ExportTableToAsync(format, path);
    }

    /// <summary>Exporta para um caminho já escolhido (usado pelo diálogo e pelo teste automático da interface).</summary>
    public async Task<HistoryExportResult?> ExportTableToAsync(ExportFormat format, string path)
    {
        if (!TryGetPeriod(out var from, out var to, out var periodError))
        {
            ShowExport(false, periodError!);
            return null;
        }

        if (Result is { } current && SelectedPeriod.Span is not null)
        {
            // Mesmo período do gráfico na tela (o período rápido "anda" com o relógio).
            from = current.From;
            to = current.To;
        }

        long intervalMs = 1000;
        if (UsesIntervalAlignment)
        {
            if (!int.TryParse(AlignmentSeconds, NumberStyles.Integer, Culture, out var seconds) || seconds < 1 || seconds > 86_400)
            {
                ShowExport(false, "Informe o intervalo de alinhamento em segundos (1 a 86 400).");
                return null;
            }

            intervalMs = seconds * 1000L;
        }

        var request = new HistoryExportRequest(
            Columns(), from, to,
            new ExportAlignmentOptions(SelectedAlignment.Value, intervalMs, KeepIncompleteRows),
            format, path, new CsvOptions(SelectedSeparator.Value, Utf8Bom), IncludeQuality, RoundToDecimals);

        IsWorking = true;
        IsExporting = true;
        ExportResult = null;
        ExportProgress = "Preparando…";
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<HistoryExportProgress>(p => ExportProgress = $"{p.Records:N0} registro(s) lidos · {p.Rows:N0} linha(s) gravadas");
            var result = await Task.Run(() => _export.ExportAsync(request, progress, _exportCts.Token));
            if (result.Success)
            {
                var dropped = result.DroppedIncomplete > 0 ? $" {result.DroppedIncomplete:N0} linha(s) incompletas foram omitidas, como pedido." : string.Empty;
                ShowExport(true, $"Exportado: {result.Rows:N0} linha(s) de {result.Records:N0} registro(s) em {path}.{dropped}");
            }
            else
            {
                ShowExport(false, result.Error ?? "Falha na exportação.");
            }

            return result;
        }
        finally
        {
            IsExporting = false;
            IsWorking = false;
            ExportProgress = string.Empty;
        }
    }

    private bool CanCancelExport() => IsExporting;

    [RelayCommand(CanExecute = nameof(CanCancelExport))]
    private void CancelExport() => _exportCts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void ExportPng()
    {
        var path = _dialogs.SaveFile("Salvar gráfico como imagem", "Imagem PNG (*.png)|*.png", SuggestedName("png"));
        if (path is not null)
        {
            ExportPngTo(path);
        }
    }

    public bool ExportPngTo(string path)
    {
        try
        {
            var bytes = RenderChartImage?.Invoke(1600, 800, false) ?? throw new InvalidOperationException("O gráfico ainda não foi desenhado.");
            File.WriteAllBytes(path, bytes);
            ShowExport(true, $"Imagem do gráfico salva em {path} (1600 × 800).");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowExport(false, $"Não foi possível salvar a imagem: {ex.Message}");
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void ExportPdf()
    {
        var path = _dialogs.SaveFile("Salvar relatório em PDF", "PDF (*.pdf)|*.pdf", SuggestedName("pdf"));
        if (path is not null)
        {
            ExportPdfTo(path);
        }
    }

    /// <summary>Relatório em PDF: gráfico como está na tela (zoom incluído) e as estatísticas de cada variável.</summary>
    public bool ExportPdfTo(string path)
    {
        if (Result is not { } result)
        {
            return false;
        }

        try
        {
            const int w = 1800;
            const int h = 760;
            var jpeg = RenderChartImage?.Invoke(w, h, true) ?? throw new InvalidOperationException("O gráfico ainda não foi desenhado.");
            var user = _session.Current is { } u ? $"{u.FullName} ({u.UserName})" : "—";
            var lines = new List<string>
            {
                $"Período: {result.From.ToLocalTime():dd/MM/yyyy HH:mm:ss} até {result.To.ToLocalTime():dd/MM/yyyy HH:mm:ss}",
                result.BucketMs > 0
                    ? $"Gráfico agregado em intervalos de {FormatDuration(TimeSpan.FromMilliseconds(result.BucketMs))} (média). Estatísticas calculadas sobre todos os registros."
                    : "Gráfico com os registros brutos. Estatísticas calculadas sobre todos os registros.",
                $"Gerado em {DateTime.Now:dd/MM/yyyy HH:mm:ss} por {user}",
            };
            var rows = SeriesItems.Select(s => (IReadOnlyList<string>)
                [s.Title, s.UnitText, s.Count, s.Min, s.Max, s.Avg, s.StdDev, s.Last, s.OnTime, s.Activations, s.Bad]).ToList();
            var report = new PdfReport(
                "Relatório de histórico", lines, jpeg, w, h,
                ["Variável", "Unidade", "Registros", "Mínimo", "Máximo", "Média", "Desvio padrão", "Último", "Tempo ligado", "Acionamentos", "Qualidade ruim"],
                rows, [2.6, 0.9, 1, 1.1, 1.1, 1.1, 1.1, 1.1, 1.1, 1, 1],
                $"CodeControl DataHub {AppInfo.Version}");
            SimplePdfWriter.Write(path, report);
            ShowExport(true, $"Relatório PDF salvo em {path}.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowExport(false, $"Não foi possível gerar o PDF: {ex.Message}");
            return false;
        }
    }

    private void ShowExport(bool success, string message)
    {
        ExportSuccess = success;
        ExportResult = message;
    }

    public static string FormatDuration(TimeSpan span)
    {
        if (span.TotalSeconds < 60)
        {
            return span.TotalSeconds == Math.Floor(span.TotalSeconds) ? $"{span.TotalSeconds:0} s" : $"{span.TotalSeconds:0.#} s";
        }

        if (span.TotalMinutes < 60)
        {
            return span.Seconds == 0 ? $"{span.TotalMinutes:0} min" : $"{(int)span.TotalMinutes} min {span.Seconds} s";
        }

        if (span.TotalHours < 24)
        {
            return span.Minutes == 0 ? $"{(int)span.TotalHours} h" : $"{(int)span.TotalHours} h {span.Minutes} min";
        }

        return span.Hours == 0 ? $"{(int)span.TotalDays} d" : $"{(int)span.TotalDays} d {span.Hours} h";
    }
}
