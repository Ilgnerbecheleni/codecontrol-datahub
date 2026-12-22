using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Application.Alarms;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Alarms;

public static class PriorityColors
{
    public static string Of(AlarmPriority priority) => priority switch
    {
        AlarmPriority.Critical => "#EF4444",
        AlarmPriority.High => "#F97316",
        AlarmPriority.Medium => "#F59E0B",
        AlarmPriority.Low => "#38BDF8",
        _ => "#94A3B8",
    };
}

public sealed class ActiveAlarmRow(ActiveAlarm a)
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;

    public ActiveAlarm Alarm { get; } = a;

    public Guid Id => Alarm.AlarmId;

    public string Name => Alarm.Name;

    public string Source => Alarm.Source;

    public string Condition => Alarm.Condition;

    public string? Message => Alarm.Message;

    public bool HasMessage => !string.IsNullOrWhiteSpace(Alarm.Message);

    public string Priority => AlarmDefinition.PriorityName(Alarm.Priority);

    public string PriorityColor => PriorityColors.Of(Alarm.Priority);

    public string State => AlarmTexts.StateText(Alarm.State, Alarm.RequiresAcknowledgement);

    public bool IsActive => Alarm.State != AlarmState.NormalUnacknowledged;

    public bool CanAcknowledge => Alarm.State is AlarmState.ActiveUnacknowledged or AlarmState.NormalUnacknowledged;

    public bool Unacknowledged => CanAcknowledge && Alarm.RequiresAcknowledgement;

    public string ActivatedAt => Alarm.ActivatedAt.ToLocalTime().ToString("dd/MM HH:mm:ss", C);

    public string Duration
    {
        get
        {
            var d = (Alarm.NormalizedAt ?? DateTimeOffset.UtcNow) - Alarm.ActivatedAt;
            return d.TotalDays >= 1 ? $"{(int)d.TotalDays} d {d.Hours} h" : d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min" : $"{Math.Max(0, (int)d.TotalSeconds)} s";
        }
    }

    public string Values => $"{Alarm.ValueAtActivation ?? "—"} → {Alarm.CurrentValue ?? "—"}";

    public string AckText => Alarm.AcknowledgedBy is { } by ? $"Reconhecido por {by} às {Alarm.AcknowledgedAt?.ToLocalTime().ToString("HH:mm:ss", C)}" : string.Empty;

    /// <summary>Mesma informação na tela = não recria a linha (evita piscar e perder a seleção).</summary>
    public string Signature => $"{Alarm.AlarmId}|{Alarm.State}|{Alarm.CurrentValue}|{Alarm.AcknowledgedAt}|{Duration}";
}

public sealed class AlarmEventRow(AlarmEventRecord e)
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;

    public string Time => e.Timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", C);

    public string Type => AlarmTexts.EventText(e.Type);

    public AlarmEventType EventType => e.Type;

    public string Name => e.AlarmName;

    public string Priority => AlarmDefinition.PriorityName(e.Priority);

    public string PriorityColor => PriorityColors.Of(e.Priority);

    public string Source => e.Source;

    public string Value => e.Value ?? "—";

    public string Condition => e.Limit ?? string.Empty;

    public string User => e.User ?? string.Empty;

    public string Duration => e.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) switch
    {
        { TotalHours: >= 1 } d => $"{(int)d.TotalHours} h {d.Minutes} min",
        { TotalMinutes: >= 1 } d => $"{(int)d.TotalMinutes} min {d.Seconds} s",
        var d => $"{d.TotalSeconds:0} s",
    } : string.Empty;

    public string Message => e.Message ?? string.Empty;
}

public sealed class AlarmDefinitionRow(AlarmDefinition d, string source, string? group)
{
    public AlarmDefinition Definition { get; } = d;

    public string Name => Definition.Name;

    public string Kind => AlarmDefinition.KindName(Definition.Kind);

    public string Source { get; } = source;

    public string Condition => Definition.DescribeCondition() + (Definition.Hysteresis > 0 ? $" · hist. {FormParser.Format(Definition.Hysteresis)}" : string.Empty)
        + (Definition.ActivationDelaySeconds > 0 ? $" · atraso {Definition.ActivationDelaySeconds} s" : string.Empty);

    public string Priority => AlarmDefinition.PriorityName(Definition.Priority);

    public string PriorityColor => PriorityColors.Of(Definition.Priority);

    public string Group { get; } = group ?? "—";

    public string Enabled => Definition.Enabled ? "Sim" : "Não";

    public bool IsEnabled => Definition.Enabled;
}

/// <summary>Tela de alarmes (seção 22): ativos com reconhecimento, histórico de eventos e cadastro.</summary>
public sealed partial class AlarmsViewModel : DocumentViewModel
{
    private readonly AlarmOperationsService _operations;
    private readonly AlarmConfigurationService _config;
    private readonly IVariableRepository _variables;
    private readonly IDeviceRepository _devices;
    private readonly IDialogService _dialogs;
    private readonly Mqtt.Poller _poller = new(TimeSpan.FromSeconds(1));

    public AlarmsViewModel(AlarmOperationsService operations, AlarmConfigurationService config, IVariableRepository variables, IDeviceRepository devices, IDialogService dialogs)
        : base("alarms", "Alarmes", "\uEA8F")
    {
        _operations = operations;
        _config = config;
        _variables = variables;
        _devices = devices;
        _dialogs = dialogs;
        SelectedPeriod = Periods[1];
        SelectedPriorityFilter = PriorityFilters[0];
        SelectedTypeFilter = TypeFilters[0];
    }

    public ObservableCollection<ActiveAlarmRow> Active { get; } = [];

    public ObservableCollection<AlarmEventRow> Events { get; } = [];

    public ObservableCollection<AlarmDefinitionRow> Definitions { get; } = [];

    public IReadOnlyList<Option<TimeSpan>> Periods { get; } =
        [new(TimeSpan.FromHours(1), "Última hora"), new(TimeSpan.FromHours(24), "Últimas 24 h"), new(TimeSpan.FromDays(7), "Últimos 7 dias"), new(TimeSpan.FromDays(30), "Últimos 30 dias"), new(TimeSpan.FromDays(365), "Último ano")];

    public IReadOnlyList<Option<AlarmPriority?>> PriorityFilters { get; } =
        [new(null, "Todas as prioridades"), .. Enum.GetValues<AlarmPriority>().Reverse().Select(p => new Option<AlarmPriority?>(p, $"{AlarmDefinition.PriorityName(p)} ou maior"))];

    public IReadOnlyList<Option<AlarmEventType?>> TypeFilters { get; } =
        [new(null, "Todos os eventos"), .. Enum.GetValues<AlarmEventType>().Select(t => new Option<AlarmEventType?>(t, AlarmTexts.EventText(t)))];

    public bool CanAcknowledge => _operations.CanAcknowledge;

    public bool CanManage => _config.CanEdit;

    [ObservableProperty]
    private bool _showActive = true;

    [ObservableProperty]
    private bool _showHistory;

    [ObservableProperty]
    private bool _showConfig;

    [ObservableProperty]
    private string? _ackComment;

    [ObservableProperty]
    private string _summaryText = "Consultando…";

    [ObservableProperty]
    private int _unacknowledgedCount;

    [ObservableProperty]
    private int _activeCount;

    [ObservableProperty]
    private bool _hasActive;

    [ObservableProperty]
    private Option<TimeSpan>? _selectedPeriod;

    [ObservableProperty]
    private Option<AlarmPriority?>? _selectedPriorityFilter;

    [ObservableProperty]
    private Option<AlarmEventType?>? _selectedTypeFilter;

    [ObservableProperty]
    private string? _search;

    [ObservableProperty]
    private string _eventsText = string.Empty;

    [ObservableProperty]
    private AlarmDefinitionRow? _selectedDefinition;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _messageSuccess = true;

    protected override async Task LoadAsync()
    {
        await RefreshActiveAsync();
        await ReloadDefinitionsAsync();
        await QueryEventsAsync();
    }

    public override void Refresh() => _poller.Tick(RefreshActiveAsync, ex => SummaryText = "Sem resposta do motor de alarmes: " + ex.Message);

    public async Task RefreshActiveAsync()
    {
        var list = await _operations.GetActiveAsync();
        var rows = list.Select(a => new ActiveAlarmRow(a)).ToList();
        if (rows.Count != Active.Count || rows.Where((r, i) => r.Signature != Active[i].Signature).Any())
        {
            Active.Clear();
            foreach (var r in rows)
            {
                Active.Add(r);
            }
        }

        ActiveCount = rows.Count(r => r.IsActive);
        UnacknowledgedCount = rows.Count(r => r.Unacknowledged);
        HasActive = rows.Count > 0;
        SummaryText = rows.Count == 0
            ? "Nenhum alarme ativo. Tudo normal."
            : $"{ActiveCount} ativo(s) · {UnacknowledgedCount} aguardando reconhecimento";
    }

    [RelayCommand]
    private async Task AcknowledgeAsync(ActiveAlarmRow? row)
    {
        var result = await _operations.AcknowledgeAsync(row?.Id, AckComment);
        Show(result.IsSuccess && result.Value.Success, result.IsSuccess ? result.Value.Message : result.ErrorMessage);
        if (result.IsSuccess && result.Value.Success)
        {
            AckComment = null;
        }

        await RefreshActiveAsync();
    }

    [RelayCommand]
    private Task AcknowledgeAllAsync() => AcknowledgeAsync(null);

    [RelayCommand]
    public async Task QueryEventsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var page = await _operations.QueryEventsAsync(new AlarmEventQuery(
            now - (SelectedPeriod?.Value ?? TimeSpan.FromDays(1)), now.AddMinutes(1), SelectedPriorityFilter?.Value, SelectedTypeFilter?.Value, null, Search, 2000));
        Events.Clear();
        foreach (var e in page.Events)
        {
            Events.Add(new AlarmEventRow(e));
        }

        EventsText = page.Events.Count == 0 ? "Nenhum evento no período." : $"{page.Events.Count} evento(s){(page.Truncated ? " (mostrando os 2 000 mais recentes; refine o filtro)" : string.Empty)}.";
    }

    public async Task ReloadDefinitionsAsync()
    {
        var alarms = await _config.ListAlarmsAsync();
        var groups = (await _config.ListGroupsAsync()).ToDictionary(g => g.Id, g => g.Name);
        var devices = (await _devices.ListAsync()).ToDictionary(d => d.Id, d => d.Name);
        var variables = (await _variables.ListAsync()).ToDictionary(v => v.Id);
        Definitions.Clear();
        foreach (var a in alarms)
        {
            var source = a.VariableId is { } vid && variables.TryGetValue(vid, out var v) ? $"{devices.GetValueOrDefault(v.DeviceId) ?? "—"} · {v.Name}"
                : a.DeviceId is { } did ? devices.GetValueOrDefault(did) ?? "—"
                : "Sistema";
            Definitions.Add(new AlarmDefinitionRow(a, source, a.NotificationGroupId is { } g ? groups.GetValueOrDefault(g) : null));
        }
    }

    [RelayCommand]
    private async Task NewAlarmAsync()
    {
        if (await _dialogs.EditAsync<AlarmEditorViewModel>(vm => vm.InitializeAsync(null), 760, 820) is { Saved: { } saved })
        {
            Show(true, $"Alarme \"{saved.Name}\" criado. O motor passa a avaliá-lo em seguida.");
            await ReloadDefinitionsAsync();
        }
    }

    [RelayCommand]
    private async Task EditAlarmAsync(AlarmDefinitionRow? row)
    {
        row ??= SelectedDefinition;
        if (row is not null && await _dialogs.EditAsync<AlarmEditorViewModel>(vm => vm.InitializeAsync(row.Definition), 760, 820) is { Saved: { } saved })
        {
            Show(true, $"Alarme \"{saved.Name}\" salvo.");
            await ReloadDefinitionsAsync();
        }
    }

    [RelayCommand]
    private async Task DuplicateAlarmAsync(AlarmDefinitionRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<AlarmEditorViewModel>(vm => vm.InitializeAsync(row.Definition, duplicate: true), 760, 820) is { Saved: { } saved })
        {
            Show(true, $"Alarme \"{saved.Name}\" criado.");
            await ReloadDefinitionsAsync();
        }
    }

    [RelayCommand]
    private async Task ToggleAlarmAsync(AlarmDefinitionRow? row)
    {
        if (row is null)
        {
            return;
        }

        var copy = row.Definition.Clone();
        copy.Enabled = !copy.Enabled;
        var result = await _config.SaveAlarmAsync(copy);
        Show(result.IsSuccess, result.IsSuccess ? $"Alarme \"{copy.Name}\" {(copy.Enabled ? "habilitado" : "desabilitado")}." : result.ErrorMessage);
        await ReloadDefinitionsAsync();
    }

    [RelayCommand]
    private async Task DeleteAlarmAsync(AlarmDefinitionRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir alarme", $"Excluir o alarme \"{row.Name}\"? Se estiver ativo, ele é encerrado com um evento no histórico. Os eventos já registrados são mantidos.", "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.DeleteAlarmAsync(row.Definition.Id);
        Show(result.IsSuccess, result.IsSuccess ? $"Alarme \"{row.Name}\" excluído." : result.ErrorMessage);
        await ReloadDefinitionsAsync();
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    private void Show(bool success, string? message)
    {
        MessageSuccess = success;
        Message = message;
    }
}
