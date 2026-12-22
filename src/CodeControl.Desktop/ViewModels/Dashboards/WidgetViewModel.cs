using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Dashboards;
using CodeControl.Core.Devices;
using CodeControl.Core.Storage;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Controls;
using CodeControl.Desktop.Converters;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CodeControl.Desktop.ViewModels.Dashboards;

/// <summary>Nome, ícone e tamanho inicial de cada tipo de componente (paleta do editor).</summary>
public sealed record WidgetKindInfo(WidgetKind Kind, string Name, string Glyph, double Width, double Height);

public static class WidgetCatalog
{
    public static IReadOnlyList<WidgetKindInfo> All { get; } =
    [
        new(WidgetKind.NumericIndicator, "Indicador numérico", "\uE9F9", 260, 140),
        new(WidgetKind.DigitalIndicator, "Indicador digital", "\uE7E8", 240, 120),
        new(WidgetKind.Gauge, "Gauge", "\uEC4A", 260, 220),
        new(WidgetKind.ProgressBar, "Barra de progresso", "\uE9D2", 320, 110),
        new(WidgetKind.Tank, "Tanque de nível", "\uE81E", 200, 280),
        new(WidgetKind.Thermometer, "Termômetro", "\uE9CA", 160, 280),
        new(WidgetKind.RealtimeChart, "Gráfico em tempo real", "\uE9D9", 480, 240),
        new(WidgetKind.HistoryChart, "Gráfico histórico", "\uE81C", 480, 240),
        new(WidgetKind.VariableTable, "Tabela de variáveis", "\uE8FD", 420, 260),
        new(WidgetKind.Text, "Texto", "\uE8D2", 320, 80),
        new(WidgetKind.Image, "Imagem", "\uEB9F", 260, 180),
        new(WidgetKind.CommunicationIndicator, "Indicador de comunicação", "\uE839", 260, 120),
        new(WidgetKind.HourMeter, "Horímetro", "\uE916", 260, 140),
        new(WidgetKind.Counter, "Contador", "\uE8EF", 260, 140),
    ];

    public static WidgetKindInfo Of(WidgetKind kind) => All.First(k => k.Kind == kind);
}

/// <summary>Uma linha do componente "Tabela de variáveis".</summary>
public sealed partial class WidgetTableRow(Guid id, string name, string unit) : ObservableObject
{
    public Guid Id { get; } = id;

    public string Name { get; } = name;

    public string Unit { get; } = unit;

    [ObservableProperty]
    private string _value = "—";

    [ObservableProperty]
    private string _quality = "—";

    [ObservableProperty]
    private bool _isGood;
}

/// <summary>Regra de cor condicional em edição.</summary>
public sealed partial class ColorRuleViewModel(Action changed) : ObservableObject
{
    [ObservableProperty]
    private Option<ConditionOperator>? _operator;

    [ObservableProperty]
    private string _valueText = "0";

    [ObservableProperty]
    private string _color = "#EF4444";

    partial void OnOperatorChanged(Option<ConditionOperator>? value) => changed();

    partial void OnValueTextChanged(string value) => changed();

    partial void OnColorChanged(string value) => changed();
}

/// <summary>Dados que a página entrega aos componentes a cada atualização (2×/s), sem I/O.</summary>
public sealed record LiveContext(
    IReadOnlyDictionary<Guid, VariableSnapshot> Snapshots,
    IReadOnlyDictionary<Guid, DeviceRuntimeStatus> Devices,
    IReadOnlyDictionary<Guid, Variable> Variables,
    IReadOnlyDictionary<Guid, Device> DeviceCatalog,
    DateTimeOffset Now);

/// <summary>
/// Componente de dashboard na tela: posição/tamanho (editáveis) e o estado ao vivo já formatado para o template.
/// Sem leitura válida, o valor fica "—" e o desenho fica vazio (nada é inventado).
/// </summary>
public sealed partial class WidgetViewModel : ObservableObject
{
    private const int MaxRealtimePoints = 1500;
    private readonly List<TimePoint> _realtime = [];
    private DateTimeOffset? _lastSample;

    public WidgetViewModel(DashboardWidget model, Action changed)
    {
        Model = model;
        Changed = changed;
        Info = WidgetCatalog.Of(model.Kind);
        _currentColor = model.Color;
        foreach (var rule in model.ColorRules)
        {
            ColorRules.Add(new ColorRuleViewModel(OnRulesChanged)
            {
                Operator = DashboardOptions.Operators.FirstOrDefault(o => o.Value == rule.Operator),
                ValueText = rule.Value.ToString(CultureInfo.CurrentCulture),
                Color = rule.Color,
            });
        }
    }

    public DashboardWidget Model { get; }

    public WidgetKindInfo Info { get; }

    private Action Changed { get; }

    public WidgetKind Kind => Model.Kind;

    public bool UsesVariable => DashboardWidget.UsesVariable(Kind);

    public bool UsesRange => DashboardWidget.UsesRange(Kind);

    public bool UsesVariableList => Kind == WidgetKind.VariableTable;

    public bool UsesDevice => Kind == WidgetKind.CommunicationIndicator;

    public bool UsesPeriod => Kind is WidgetKind.RealtimeChart or WidgetKind.HistoryChart or WidgetKind.HourMeter or WidgetKind.Counter;

    public bool UsesStateTexts => Kind == WidgetKind.DigitalIndicator;

    public bool UsesFreeText => Kind == WidgetKind.Text;

    public bool UsesImage => Kind == WidgetKind.Image;

    public bool NeedsHistory => Kind is WidgetKind.HistoryChart or WidgetKind.HourMeter or WidgetKind.Counter;

    public ObservableCollection<ColorRuleViewModel> ColorRules { get; } = [];

    public ObservableCollection<WidgetTableRow> TableRows { get; } = [];

    [ObservableProperty]
    private bool _isSelected;

    // ---------- Layout ----------

    public double X
    {
        get => Model.X;
        set => SetModel(Model.X, Math.Round(value), v => Model.X = v);
    }

    public double Y
    {
        get => Model.Y;
        set => SetModel(Model.Y, Math.Round(value), v => Model.Y = v);
    }

    public double Width
    {
        get => Model.Width;
        set => SetModel(Model.Width, Math.Round(Math.Max(DashboardWidget.MinSize, value)), v => Model.Width = v);
    }

    public double Height
    {
        get => Model.Height;
        set => SetModel(Model.Height, Math.Round(Math.Max(DashboardWidget.MinSize, value)), v => Model.Height = v);
    }

    // ---------- Propriedades ----------

    public string Title
    {
        get => Model.Title;
        set
        {
            SetModel(Model.Title, value ?? string.Empty, v => Model.Title = v);
            OnPropertyChanged(nameof(DisplayTitle));
        }
    }

    [ObservableProperty]
    private string _displayTitle = string.Empty;

    public Guid? VariableId
    {
        get => Model.VariableId;
        set
        {
            SetModel(Model.VariableId, value, v => Model.VariableId = v);
            _realtime.Clear();
            Points = [];
        }
    }

    public Guid? DeviceId
    {
        get => Model.DeviceId;
        set => SetModel(Model.DeviceId, value, v => Model.DeviceId = v);
    }

    public string? Unit
    {
        get => Model.Unit;
        set => SetModel(Model.Unit, string.IsNullOrWhiteSpace(value) ? null : value, v => Model.Unit = v);
    }

    public string MinText
    {
        get => Model.Min is { } v ? v.ToString(CultureInfo.CurrentCulture) : string.Empty;
        set => SetModel(Model.Min, ParseOptional(value), v => Model.Min = v);
    }

    public string MaxText
    {
        get => Model.Max is { } v ? v.ToString(CultureInfo.CurrentCulture) : string.Empty;
        set => SetModel(Model.Max, ParseOptional(value), v => Model.Max = v);
    }

    public string DecimalsText
    {
        get => Model.Decimals?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        set => SetModel(Model.Decimals, int.TryParse(value, NumberStyles.Integer, CultureInfo.CurrentCulture, out var d) ? d : null, v => Model.Decimals = v);
    }

    public double FontSize
    {
        get => Model.FontSize;
        set => SetModel(Model.FontSize, Math.Clamp(Math.Round(value), 8, 160), v => Model.FontSize = v);
    }

    public string Color
    {
        get => Model.Color;
        set
        {
            if (Dashboard.IsColor(value))
            {
                SetModel(Model.Color, value, v => Model.Color = v);
            }
        }
    }

    public string BackgroundColor
    {
        get => Model.BackgroundColor ?? string.Empty;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                SetModel(Model.BackgroundColor, null, v => Model.BackgroundColor = v);
            }
            else if (Dashboard.IsColor(value))
            {
                SetModel(Model.BackgroundColor, value, v => Model.BackgroundColor = v);
            }

            OnPropertyChanged(nameof(HasCustomBackground));
        }
    }

    public bool HasCustomBackground => Model.BackgroundColor is not null;

    public string? Text
    {
        get => Model.Text;
        set => SetModel(Model.Text, value, v => Model.Text = v);
    }

    public string? OffText
    {
        get => Model.OffText;
        set => SetModel(Model.OffText, value, v => Model.OffText = v);
    }

    public int PeriodMinutes
    {
        get => Model.PeriodMinutes;
        set
        {
            SetModel(Model.PeriodMinutes, Math.Clamp(value, 1, 60 * 24 * 31), v => Model.PeriodMinutes = v);
            SpanMs = Model.PeriodMinutes * 60_000L;
        }
    }

    [ObservableProperty]
    private string? _imagePath;

    // ---------- Estado ao vivo ----------

    [ObservableProperty]
    private string _valueText = "—";

    [ObservableProperty]
    private string _unitText = string.Empty;

    [ObservableProperty]
    private string _subtitle = string.Empty;

    [ObservableProperty]
    private double _fraction;

    [ObservableProperty]
    private bool _hasValue;

    [ObservableProperty]
    private string _currentColor;

    [ObservableProperty]
    private string _qualityText = string.Empty;

    [ObservableProperty]
    private bool _isGood = true;

    [ObservableProperty]
    private bool _isOn;

    [ObservableProperty]
    private string _rangeMinText = string.Empty;

    [ObservableProperty]
    private string _rangeMaxText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<TimePoint> _points = [];

    [ObservableProperty]
    private long _spanMs = 3_600_000;

    [ObservableProperty]
    private long _chartEndMs;

    [ObservableProperty]
    private bool _isStep;

    [ObservableProperty]
    private int _decimals = 1;

    /// <summary>Resultado da última consulta ao histórico (gráfico histórico, horímetro, contador).</summary>
    public HistorySeries? HistorySeries { get; private set; }

    private void SetModel<T>(T current, T value, Action<T> set, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        set(value);
        OnPropertyChanged(name);
        Changed();
    }

    private static double? ParseOptional(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null
        : double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var v) ? v
        : null;

    public void AddColorRule()
    {
        ColorRules.Add(new ColorRuleViewModel(OnRulesChanged) { Operator = DashboardOptions.Operators[0], ValueText = "0", Color = "#EF4444" });
        OnRulesChanged();
    }

    public void RemoveColorRule(ColorRuleViewModel rule)
    {
        ColorRules.Remove(rule);
        OnRulesChanged();
    }

    private void OnRulesChanged()
    {
        Model.ColorRules = [.. ColorRules
            .Where(r => r.Operator is not null && Dashboard.IsColor(r.Color) && double.TryParse(r.ValueText, NumberStyles.Float, CultureInfo.CurrentCulture, out _))
            .Select(r => new ColorRule(r.Operator!.Value, double.Parse(r.ValueText, NumberStyles.Float, CultureInfo.CurrentCulture), r.Color))];
        Changed();
    }

    /// <summary>Recebe o resultado da consulta periódica ao histórico (feita pela página, fora da thread de desenho).</summary>
    public void ApplyHistory(HistorySeries? series, DateTimeOffset end)
    {
        HistorySeries = series;
        if (Kind == WidgetKind.HistoryChart)
        {
            Points = series?.Points.Select(p => new TimePoint(p.T, p.Avg)).ToList() ?? [];
            ChartEndMs = end.ToUnixTimeMilliseconds();
        }
    }

    public void Update(LiveContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var variable = Model.VariableId is { } vid ? ctx.Variables.GetValueOrDefault(vid) : null;
        var deviceName = variable is not null && ctx.DeviceCatalog.TryGetValue(variable.DeviceId, out var dev) ? dev.Name : null;
        DisplayTitle = Model.Title.Length > 0 ? Model.Title
            : Kind == WidgetKind.CommunicationIndicator && Model.DeviceId is { } d && ctx.DeviceCatalog.TryGetValue(d, out var device) ? device.Name
            : variable?.Name ?? Info.Name;
        Decimals = Model.Decimals ?? variable?.Decimals ?? 1;
        UnitText = Model.Unit ?? variable?.Unit ?? string.Empty;
        SpanMs = Model.PeriodMinutes * 60_000L;

        switch (Kind)
        {
            case WidgetKind.Text:
            case WidgetKind.Image:
                return;
            case WidgetKind.CommunicationIndicator:
                UpdateCommunication(ctx);
                return;
            case WidgetKind.VariableTable:
                UpdateTable(ctx);
                return;
        }

        if (variable is null)
        {
            ValueText = "—";
            HasValue = false;
            Subtitle = Model.VariableId is null ? "Escolha a variável" : "Variável removida";
            return;
        }

        var snapshot = ctx.Snapshots.GetValueOrDefault(variable.Id);
        var number = snapshot?.Value.AsDouble();
        HasValue = snapshot is not null && snapshot.Value.HasValue;
        IsGood = snapshot?.Quality == DataQuality.Good;
        QualityText = snapshot is null ? "SEM LEITURA" : DisplayText.For(snapshot.Quality);
        CurrentColor = Model.ColorFor(number);
        IsStep = variable.DataType == DataType.Boolean;
        var min = Model.Min ?? variable.MinValue ?? 0;
        var max = Model.Max ?? variable.MaxValue ?? 100;
        RangeMinText = Dashboard.FormatNumber(min, Decimals);
        RangeMaxText = Dashboard.FormatNumber(max, Decimals);
        Fraction = number is { } n && max > min ? Math.Clamp((n - min) / (max - min), 0, 1) : 0;
        IsOn = number is { } on && on >= 0.5;

        ValueText = Kind switch
        {
            WidgetKind.DigitalIndicator => !HasValue ? "—" : IsOn ? (string.IsNullOrWhiteSpace(Model.Text) ? "Ligado" : Model.Text!) : (string.IsNullOrWhiteSpace(Model.OffText) ? "Desligado" : Model.OffText!),
            WidgetKind.Counter => number is { } c ? c.ToString("N0", CultureInfo.CurrentCulture) : snapshot is { Value.HasValue: true } ? snapshot.Value.Format(0) : "—",
            WidgetKind.HourMeter => HistorySeries?.Statistics.OnTimeMs is { } ms ? FormatHours(TimeSpan.FromMilliseconds(ms)) : "—",
            _ => HasValue ? snapshot!.Value.Format(Decimals) : "—",
        };

        Subtitle = Kind switch
        {
            WidgetKind.HourMeter => HistorySeries is null ? $"Aguardando histórico · {PeriodText()}"
                : $"Ligado {PeriodText()} · {HistorySeries.Statistics.Activations ?? 0:N0} acionamento(s) · agora {(IsOn ? "ligado" : "desligado")}",
            WidgetKind.Counter => HistorySeries?.Statistics is { Min: { } lo, Max: { } hi }
                ? $"{PeriodText()}: mín {lo.ToString("N0", CultureInfo.CurrentCulture)} · máx {hi.ToString("N0", CultureInfo.CurrentCulture)}"
                : PeriodText(),
            _ => deviceName ?? string.Empty,
        };

        if (Kind == WidgetKind.RealtimeChart && snapshot?.Timestamp is { } ts && number is { } value && ts != _lastSample)
        {
            _lastSample = ts;
            _realtime.Add(new TimePoint(ts.ToUnixTimeMilliseconds(), value));
            var cutoff = ctx.Now.ToUnixTimeMilliseconds() - SpanMs;
            _realtime.RemoveAll(p => p.T < cutoff);
            if (_realtime.Count > MaxRealtimePoints)
            {
                _realtime.RemoveRange(0, _realtime.Count - MaxRealtimePoints);
            }

            Points = [.. _realtime];
            ChartEndMs = ctx.Now.ToUnixTimeMilliseconds();
        }
        else if (Kind == WidgetKind.RealtimeChart)
        {
            ChartEndMs = ctx.Now.ToUnixTimeMilliseconds();
        }
    }

    private string PeriodText() => Model.PeriodMinutes switch
    {
        < 60 => $"nos últimos {Model.PeriodMinutes} min",
        60 => "na última hora",
        < 1440 => $"nas últimas {Model.PeriodMinutes / 60} h",
        1440 => "nas últimas 24 h",
        _ => $"nos últimos {Model.PeriodMinutes / 1440} dias",
    };

    private static string FormatHours(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes:00} min" : $"{span.Minutes} min {span.Seconds:00} s";

    private void UpdateCommunication(LiveContext ctx)
    {
        if (Model.DeviceId is not { } id || !ctx.DeviceCatalog.ContainsKey(id))
        {
            ValueText = "—";
            Subtitle = Model.DeviceId is null ? "Escolha o dispositivo" : "Dispositivo removido";
            CurrentColor = "#64748B";
            HasValue = false;
            return;
        }

        var status = ctx.Devices.GetValueOrDefault(id);
        var state = status?.State ?? (ctx.DeviceCatalog[id].Enabled ? DeviceConnectionState.Disconnected : DeviceConnectionState.Disabled);
        ValueText = DisplayText.For(state);
        HasValue = true;
        IsOn = state == DeviceConnectionState.Connected;
        CurrentColor = state switch
        {
            DeviceConnectionState.Connected => "#22C55E",
            DeviceConnectionState.Connecting or DeviceConnectionState.Reconnecting or DeviceConnectionState.WaitingData => "#F59E0B",
            DeviceConnectionState.Disabled => "#64748B",
            _ => "#EF4444",
        };
        Subtitle = status?.LastCommunication is { } last
            ? $"Última comunicação {last.ToLocalTime():HH:mm:ss}" + (status.LastResponseTimeMs is { } rt ? $" · {rt:0} ms" : string.Empty)
            : "Sem comunicação registrada";
    }

    private void UpdateTable(LiveContext ctx)
    {
        var ids = Model.VariableIds;
        if (TableRows.Count != ids.Count || !TableRows.Select(r => r.Id).SequenceEqual(ids))
        {
            TableRows.Clear();
            foreach (var id in ids)
            {
                if (ctx.Variables.TryGetValue(id, out var v))
                {
                    TableRows.Add(new WidgetTableRow(id, v.Name, v.Unit ?? string.Empty));
                }
            }
        }

        foreach (var row in TableRows)
        {
            var variable = ctx.Variables.GetValueOrDefault(row.Id);
            var snapshot = ctx.Snapshots.GetValueOrDefault(row.Id);
            row.Value = snapshot is { Value.HasValue: true } && variable is not null ? snapshot.Value.Format(Model.Decimals ?? variable.Decimals) : "—";
            row.Quality = snapshot is null ? "—" : DisplayText.For(snapshot.Quality);
            row.IsGood = snapshot?.Quality == DataQuality.Good;
        }

        Subtitle = TableRows.Count == 0 ? "Escolha as variáveis" : string.Empty;
    }

    /// <summary>Avisa o template que o layout mudou depois de mover/redimensionar pela página.</summary>
    public void NotifyLayout()
    {
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(Width));
        OnPropertyChanged(nameof(Height));
    }
}

public static class DashboardOptions
{
    public static IReadOnlyList<Option<ConditionOperator>> Operators { get; } =
    [
        new(ConditionOperator.GreaterThan, "maior que"),
        new(ConditionOperator.GreaterOrEqual, "maior ou igual a"),
        new(ConditionOperator.LessThan, "menor que"),
        new(ConditionOperator.LessOrEqual, "menor ou igual a"),
        new(ConditionOperator.Equal, "igual a"),
        new(ConditionOperator.NotEqual, "diferente de"),
    ];

    public static IReadOnlyList<string> Palette { get; } =
        ["#2684FF", "#38BDF8", "#14B8A6", "#22C55E", "#84CC16", "#F59E0B", "#F97316", "#EF4444", "#EC4899", "#A855F7", "#94A3B8", "#F1F5F9"];

    public static IReadOnlyList<Option<int>> Periods { get; } =
    [
        new(5, "5 minutos"),
        new(15, "15 minutos"),
        new(60, "1 hora"),
        new(360, "6 horas"),
        new(1440, "24 horas"),
        new(10080, "7 dias"),
        new(43200, "30 dias"),
    ];
}
