using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CodeControl.Application.Alarms;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using CodeControl.Core.Variables;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Alarms;

/// <summary>Opções de texto em português usadas nas telas de alarme.</summary>
public static class AlarmTexts
{
    public static IReadOnlyList<Option<AlarmKind>> Kinds { get; } =
        [.. Enum.GetValues<AlarmKind>().Select(k => new Option<AlarmKind>(k, AlarmDefinition.KindName(k)))];

    public static IReadOnlyList<Option<AlarmPriority>> Priorities { get; } =
        [.. Enum.GetValues<AlarmPriority>().Reverse().Select(p => new Option<AlarmPriority>(p, AlarmDefinition.PriorityName(p)))];

    public static string StateText(AlarmState state, bool requiresAck) => state switch
    {
        AlarmState.ActiveUnacknowledged => requiresAck ? "Ativo · sem reconhecimento" : "Ativo",
        AlarmState.ActiveAcknowledged => "Ativo · reconhecido",
        _ => "Normalizado · sem reconhecimento",
    };

    public static string EventText(AlarmEventType type) => type switch
    {
        AlarmEventType.Activated => "Ativação",
        AlarmEventType.Normalized => "Normalização",
        _ => "Reconhecimento",
    };
}

/// <summary>Cadastro de um alarme (seção 22): tipo, condição, histerese, atrasos, prioridade e notificação.</summary>
public sealed partial class AlarmEditorViewModel(AlarmConfigurationService config, IVariableRepository variables, IDeviceRepository devices) : ObservableObject, IEditorDialog
{
    private AlarmDefinition? _original;
    private Dictionary<Guid, Variable> _variables = [];

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uEA8F";

    public string SaveText => "Salvar alarme";

    public AlarmDefinition? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public IReadOnlyList<Option<AlarmKind>> Kinds => AlarmTexts.Kinds;

    public IReadOnlyList<Option<AlarmPriority>> Priorities => AlarmTexts.Priorities;

    public IReadOnlyList<Option<bool>> DigitalStates { get; } = [new(true, "Ligado (1 / verdadeiro)"), new(false, "Desligado (0 / falso)")];

    public ObservableCollection<Option<Guid?>> VariableOptions { get; } = [];

    public ObservableCollection<Option<Guid?>> DeviceOptions { get; } = [];

    public ObservableCollection<Option<Guid?>> GroupOptions { get; } = [];

    public string FieldsHint => "Campos: " + string.Join(" ", MessageTemplate.Fields.Select(f => "{" + f + "}"));

    [ObservableProperty]
    private string _windowTitle = "Novo alarme";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string? _description;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesVariable), nameof(UsesDevice), nameof(UsesLimit), nameof(UsesHysteresis), nameof(IsDigital), nameof(LimitLabel), nameof(LimitHint), nameof(KindHint))]
    private Option<AlarmKind>? _selectedKind;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LimitLabel))]
    private Guid? _variableId;

    [ObservableProperty]
    private Guid? _deviceId;

    [ObservableProperty]
    private string _limit = string.Empty;

    [ObservableProperty]
    private Option<bool>? _selectedDigitalState;

    [ObservableProperty]
    private string _hysteresis = "0";

    [ObservableProperty]
    private string _activationDelay = "0";

    [ObservableProperty]
    private string _normalizationDelay = "0";

    [ObservableProperty]
    private Option<AlarmPriority>? _selectedPriority;

    [ObservableProperty]
    private bool _requiresAcknowledgement = true;

    [ObservableProperty]
    private Guid? _groupId;

    [ObservableProperty]
    private bool _notifyOnActivation = true;

    [ObservableProperty]
    private bool _notifyOnNormalization;

    [ObservableProperty]
    private string _repeatMinutes = "0";

    [ObservableProperty]
    private string _minIntervalMinutes = "1";

    [ObservableProperty]
    private string? _subject;

    [ObservableProperty]
    private string? _message;

    private AlarmKind Kind => SelectedKind?.Value ?? AlarmKind.High;

    public bool UsesVariable => AlarmDefinition.UsesVariable(Kind);

    public bool UsesDevice => Kind == AlarmKind.CommunicationLoss;

    public bool UsesLimit => AlarmDefinition.UsesLimit(Kind);

    public bool UsesHysteresis => AlarmDefinition.UsesHysteresis(Kind);

    public bool IsDigital => Kind == AlarmKind.DigitalState;

    public string LimitLabel => Kind switch
    {
        AlarmKind.Stale => "Tempo máximo sem leitura (s) *",
        AlarmKind.LowDiskSpace => "Espaço livre mínimo (MB) *",
        AlarmKind.BufferNearLimit => "Ocupação do buffer (%) *",
        _ => VariableId is { } id && _variables.TryGetValue(id, out var v) && !string.IsNullOrWhiteSpace(v.Unit) ? $"Limite ({v.Unit}) *" : "Limite *",
    };

    public string LimitHint => Kind switch
    {
        AlarmKind.HighHigh or AlarmKind.High => "Ativa quando o valor fica ACIMA do limite.",
        AlarmKind.Low or AlarmKind.LowLow => "Ativa quando o valor fica ABAIXO do limite.",
        AlarmKind.Stale => "Ativa quando a variável fica sem leitura boa por mais que este tempo (só com a aquisição rodando).",
        AlarmKind.LowDiskSpace => "Disco da pasta do histórico.",
        AlarmKind.BufferNearLimit => "Maior ocupação entre os buffers offline dos bancos externos.",
        _ => string.Empty,
    };

    public string KindHint => Kind switch
    {
        AlarmKind.CommunicationLoss => "Ativa quando o dispositivo fica desconectado, reconectando ou em falha (com a aquisição rodando). Use o atraso para tolerar quedas curtas.",
        AlarmKind.DatabaseFailure => "Ativa quando algum banco externo habilitado fica indisponível ou o histórico local é bloqueado.",
        AlarmKind.MqttFailure => "Ativa quando alguma conexão MQTT externa fica desconectada.",
        AlarmKind.DigitalState => "Ativa quando a variável fica no estado escolhido.",
        _ => "Leitura com qualidade ruim não ativa nem normaliza: o alarme mantém o estado até chegar uma leitura boa.",
    };

    public async Task InitializeAsync(AlarmDefinition? alarm, bool duplicate = false)
    {
        var deviceList = await devices.ListAsync();
        var deviceMap = deviceList.ToDictionary(d => d.Id);
        var variableList = await variables.ListAsync();
        _variables = variableList.ToDictionary(v => v.Id);
        VariableOptions.Add(new Option<Guid?>(null, "(escolha a variável)"));
        foreach (var v in variableList.OrderBy(v => deviceMap.GetValueOrDefault(v.DeviceId)?.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            VariableOptions.Add(new Option<Guid?>(v.Id, $"{deviceMap.GetValueOrDefault(v.DeviceId)?.Name ?? "—"} · {v.Name}{(string.IsNullOrWhiteSpace(v.Unit) ? string.Empty : $" ({v.Unit})")}"));
        }

        DeviceOptions.Add(new Option<Guid?>(null, "(escolha o dispositivo)"));
        foreach (var d in deviceList.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            DeviceOptions.Add(new Option<Guid?>(d.Id, d.Name));
        }

        GroupOptions.Add(new Option<Guid?>(null, "(sem notificação por e-mail)"));
        foreach (var g in await config.ListGroupsAsync())
        {
            GroupOptions.Add(new Option<Guid?>(g.Id, $"{g.Name} · {g.Recipients.Count} destinatário(s){(g.Enabled ? string.Empty : " · desativado")}"));
        }

        SelectedKind = Kinds.First(k => k.Value == AlarmKind.High);
        SelectedPriority = Priorities.First(p => p.Value == AlarmPriority.Medium);
        SelectedDigitalState = DigitalStates[0];
        if (alarm is null)
        {
            return;
        }

        _original = duplicate ? null : alarm;
        var c = CultureInfo.CurrentCulture;
        WindowTitle = duplicate ? $"Duplicar alarme — {alarm.Name}" : $"Editar alarme — {alarm.Name}";
        Name = duplicate ? alarm.Name + " (cópia)" : alarm.Name;
        Description = alarm.Description;
        Enabled = alarm.Enabled;
        SelectedKind = Kinds.First(k => k.Value == alarm.Kind);
        VariableId = alarm.VariableId;
        DeviceId = alarm.DeviceId;
        Limit = FormParser.Format(alarm.Limit);
        SelectedDigitalState = DigitalStates.First(d => d.Value == alarm.DigitalState);
        Hysteresis = FormParser.Format(alarm.Hysteresis);
        ActivationDelay = alarm.ActivationDelaySeconds.ToString(c);
        NormalizationDelay = alarm.NormalizationDelaySeconds.ToString(c);
        SelectedPriority = Priorities.First(p => p.Value == alarm.Priority);
        RequiresAcknowledgement = alarm.RequiresAcknowledgement;
        GroupId = alarm.NotificationGroupId;
        NotifyOnActivation = alarm.NotifyOnActivation;
        NotifyOnNormalization = alarm.NotifyOnNormalization;
        RepeatMinutes = alarm.RepeatMinutes.ToString(c);
        MinIntervalMinutes = alarm.MinNotificationIntervalMinutes.ToString(c);
        Subject = alarm.Subject;
        Message = alarm.Message;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var p = new FormParser();
        var alarm = new AlarmDefinition
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            Description = Description,
            Enabled = Enabled,
            Kind = Kind,
            VariableId = UsesVariable ? VariableId : null,
            DeviceId = UsesDevice ? DeviceId : null,
            Limit = UsesLimit ? p.OptionalDouble(Limit, LimitLabel.TrimEnd(' ', '*')) : null,
            DigitalState = SelectedDigitalState?.Value ?? true,
            Hysteresis = UsesHysteresis ? p.Double(string.IsNullOrWhiteSpace(Hysteresis) ? "0" : Hysteresis, "Histerese") : 0,
            ActivationDelaySeconds = p.Int(ActivationDelay, "Atraso para ativar"),
            NormalizationDelaySeconds = p.Int(NormalizationDelay, "Atraso para normalizar"),
            Priority = SelectedPriority?.Value ?? AlarmPriority.Medium,
            RequiresAcknowledgement = RequiresAcknowledgement,
            NotificationGroupId = GroupId,
            NotifyOnActivation = NotifyOnActivation,
            NotifyOnNormalization = NotifyOnNormalization,
            RepeatMinutes = p.Int(RepeatMinutes, "Repetição"),
            MinNotificationIntervalMinutes = p.Int(MinIntervalMinutes, "Intervalo mínimo entre e-mails"),
            Subject = Subject,
            Message = Message,
        };
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        var result = await config.SaveAlarmAsync(alarm);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        Saved = result.Value;
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}

/// <summary>Grupo de destinatários de e-mail.</summary>
public sealed partial class NotificationGroupEditorViewModel(AlarmConfigurationService config) : ObservableObject, IEditorDialog
{
    private NotificationGroup? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE716";

    public string SaveText => "Salvar grupo";

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    [ObservableProperty]
    private string _windowTitle = "Novo grupo de notificação";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string _recipients = string.Empty;

    public void Initialize(NotificationGroup? group)
    {
        _original = group;
        if (group is null)
        {
            return;
        }

        WindowTitle = $"Editar grupo — {group.Name}";
        Name = group.Name;
        Enabled = group.Enabled;
        Recipients = string.Join(Environment.NewLine, group.Recipients);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var group = new NotificationGroup { Id = _original?.Id ?? Guid.CreateVersion7(), Name = Name, Enabled = Enabled, Recipients = EmailAddress.Split(Recipients) };
        var result = await config.SaveGroupAsync(group);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
