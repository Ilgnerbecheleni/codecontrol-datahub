using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CodeControl.Application.Devices;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Variables;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

/// <summary>Variável que pode entrar numa republicação (caixa de seleção na lista).</summary>
public sealed partial class PublishableVariableRow(Variable variable, Device device) : ObservableObject
{
    public Variable Variable { get; } = variable;

    public Device Device { get; } = device;

    public string DeviceName => Device.Name;

    public string Name => Variable.Name;

    public string Details => $"{Variable.DataType}{(string.IsNullOrEmpty(Variable.Unit) ? string.Empty : " · " + Variable.Unit)} · {Device.Protocol.DisplayName()}";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Republicação (gateway, seção 26): o que publicar, onde, quando e em qual formato. Com prévia do tópico e do payload.</summary>
public sealed partial class MqttPublicationEditorViewModel(MqttConfigurationService config, DeviceService devices, VariableService variables)
    : ObservableObject, IEditorDialog
{
    private MqttPublication? _original;
    private List<PublishableVariableRow> _all = [];

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE8AB";

    public string SaveText => "Salvar republicação";

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public ObservableCollection<MqttSourceOption> Targets { get; } = [];

    public ObservableCollection<PublishableVariableRow> VisibleVariables { get; } = [];

    public IReadOnlyList<Option<int>> QosOptions { get; } = QosChoices.All;

    public IReadOnlyList<Option<PublicationTrigger>> Triggers { get; } =
    [
        new(PublicationTrigger.OnChange, "Quando o valor ou a qualidade mudar"),
        new(PublicationTrigger.Interval, "Periodicamente (a cada intervalo)"),
        new(PublicationTrigger.IntervalAndChange, "Na mudança e também periodicamente"),
    ];

    public IReadOnlyList<Option<PublicationPayloadFormat>> Formats { get; } =
    [
        new(PublicationPayloadFormat.Json, "JSON por variável (valor, unidade, qualidade, horário)"),
        new(PublicationPayloadFormat.Value, "Valor simples (texto)"),
        new(PublicationPayloadFormat.GroupedJson, "JSON agrupado (todas as variáveis numa mensagem)"),
        new(PublicationPayloadFormat.Template, "Template personalizado"),
    ];

    [ObservableProperty]
    private string _windowTitle = "Nova republicação MQTT";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TopicPreview))]
    private MqttSourceOption? _selectedTarget;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TopicPreview), nameof(PayloadPreview))]
    private string _topicTemplate = "datahub/{device}/{variable}";

    [ObservableProperty]
    private Option<int>? _selectedQos;

    [ObservableProperty]
    private bool _retain;

    [ObservableProperty]
    private bool _bufferOffline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IntervalLabel))]
    private Option<PublicationTrigger>? _selectedTrigger;

    [ObservableProperty]
    private string _intervalMs = "1000";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTemplate), nameof(TopicPreview), nameof(PayloadPreview))]
    private Option<PublicationPayloadFormat>? _selectedFormat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PayloadPreview))]
    private string _template = "{\"tag\": \"{{device}}.{{variable}}\", \"v\": {{value}}, \"q\": \"{{quality}}\", \"ts\": \"{{timestamp}}\"}";

    [ObservableProperty]
    private bool _publishBadQuality = true;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string? _filter;

    [ObservableProperty]
    private string _selectionText = "Nenhuma variável selecionada";

    public bool IsTemplate => SelectedFormat?.Value == PublicationPayloadFormat.Template;

    public string IntervalLabel => SelectedTrigger?.Value == PublicationTrigger.OnChange
        ? "Intervalo mínimo entre mensagens (ms) *"
        : "Intervalo de publicação (ms) *";

    private PublishableVariableRow? FirstSelected => _all.FirstOrDefault(v => v.IsSelected) ?? _all.FirstOrDefault();

    /// <summary>Tópico resultante para a primeira variável selecionada.</summary>
    public string TopicPreview
    {
        get
        {
            if (FirstSelected is not { } row)
            {
                return "Selecione variáveis para ver o tópico.";
            }

            var topic = PublicationTopic.Render(TopicTemplate ?? string.Empty, row.Device.Name, row.Variable.Name, row.Variable.Group ?? row.Device.Group);
            var error = MqttTopic.ValidateTopicName(topic);
            var loop = error is null && MqttLoopGuard.LoopsBack(SelectedTarget?.Id, row.Device, row.Variable, topic);
            return error is not null ? $"{topic}  ⚠ {error}" : loop ? $"{topic}  ⚠ voltaria para a própria variável (loop)" : topic;
        }
    }

    /// <summary>Exemplo do payload (valor 23,5 GOOD agora): mostra o formato, não um valor real.</summary>
    public string PayloadPreview
    {
        get
        {
            var row = FirstSelected;
            var sample = new PublicationValue(
                row?.Device.Name ?? "Dispositivo", row?.Variable.Name ?? "Variavel", row?.Variable.Group, row?.Variable.Unit ?? "°C",
                VariableValue.FromNumber(23.5), DataQuality.Good, DateTimeOffset.UtcNow, 235);
            return (SelectedFormat?.Value ?? PublicationPayloadFormat.Json) switch
            {
                PublicationPayloadFormat.Value => PublicationPayload.ForValue(sample),
                PublicationPayloadFormat.GroupedJson => PublicationPayload.ForGroup([sample, sample with { Variable = "Outra", Unit = "bar", Value = VariableValue.FromNumber(4.2) }], DateTimeOffset.UtcNow),
                PublicationPayloadFormat.Template => PublicationPayload.ForTemplate(Template ?? string.Empty, sample),
                _ => PublicationPayload.ForJson(sample),
            };
        }
    }

    public async Task InitializeAsync(MqttPublication? publication)
    {
        Targets.Add(new MqttSourceOption(null, "Broker interno do DataHub"));
        foreach (var connection in await config.ListConnectionsAsync())
        {
            Targets.Add(new MqttSourceOption(connection.Id, $"{connection.Name} ({connection.Endpoint})"));
        }

        var deviceMap = (await devices.ListAsync()).ToDictionary(d => d.Id);
        _all = [.. (await variables.ListAsync())
            .Where(v => deviceMap.ContainsKey(v.DeviceId))
            .Select(v => new PublishableVariableRow(v, deviceMap[v.DeviceId]))
            .OrderBy(r => r.DeviceName, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];
        foreach (var row in _all)
        {
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PublishableVariableRow.IsSelected))
                {
                    UpdateSelection();
                }
            };
        }

        SelectedTarget = Targets[0];
        SelectedQos = QosOptions[1];
        SelectedTrigger = Triggers[0];
        SelectedFormat = Formats[0];
        _original = publication;
        if (publication is not null)
        {
            WindowTitle = $"Editar republicação — {publication.Name}";
            Name = publication.Name;
            SelectedTarget = Targets.FirstOrDefault(t => t.Id == publication.ConnectionId) ?? Targets[0];
            TopicTemplate = publication.TopicTemplate;
            SelectedQos = QosOptions.First(q => q.Value == publication.Qos);
            Retain = publication.Retain;
            BufferOffline = publication.BufferOffline;
            SelectedTrigger = Triggers.First(t => t.Value == publication.Trigger);
            IntervalMs = publication.IntervalMs.ToString(CultureInfo.CurrentCulture);
            SelectedFormat = Formats.First(f => f.Value == publication.Format);
            Template = publication.Template ?? Template;
            PublishBadQuality = publication.PublishBadQuality;
            Enabled = publication.Enabled;
            var ids = publication.VariableIds.ToHashSet();
            foreach (var row in _all.Where(r => ids.Contains(r.Variable.Id)))
            {
                row.IsSelected = true;
            }
        }

        ApplyFilter();
        UpdateSelection();
    }

    partial void OnFilterChanged(string? value) => ApplyFilter();

    private void ApplyFilter()
    {
        var term = Filter?.Trim();
        VisibleVariables.Clear();
        // As já selecionadas aparecem primeiro (ordem estável: dispositivo e nome).
        foreach (var row in _all.OrderByDescending(r => r.IsSelected).Where(r => string.IsNullOrEmpty(term) ||
                                            r.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
                                            r.DeviceName.Contains(term, StringComparison.CurrentCultureIgnoreCase)))
        {
            VisibleVariables.Add(row);
        }
    }

    private void UpdateSelection()
    {
        var count = _all.Count(r => r.IsSelected);
        SelectionText = count == 0 ? "Nenhuma variável selecionada" : $"{count} variável(is) selecionada(s)";
        OnPropertyChanged(nameof(TopicPreview));
        OnPropertyChanged(nameof(PayloadPreview));
    }

    [RelayCommand]
    private void SelectVisible()
    {
        foreach (var row in VisibleVariables)
        {
            row.IsSelected = true;
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var row in _all)
        {
            row.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var p = new FormParser();
        var publication = new MqttPublication
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            ConnectionId = SelectedTarget?.Id,
            VariableIds = [.. _all.Where(r => r.IsSelected).Select(r => r.Variable.Id)],
            TopicTemplate = TopicTemplate,
            Qos = SelectedQos?.Value ?? 1,
            Retain = Retain,
            BufferOffline = BufferOffline,
            Trigger = SelectedTrigger?.Value ?? PublicationTrigger.OnChange,
            IntervalMs = p.Int(IntervalMs, "Intervalo"),
            Format = SelectedFormat?.Value ?? PublicationPayloadFormat.Json,
            Template = IsTemplate ? Template : _original?.Template,
            PublishBadQuality = PublishBadQuality,
            Enabled = Enabled,
        };
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        var result = await config.SavePublicationAsync(publication);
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
