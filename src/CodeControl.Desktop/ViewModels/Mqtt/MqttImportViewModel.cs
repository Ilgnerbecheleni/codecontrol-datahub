using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Variables;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

/// <summary>Campo do payload que pode virar variável (seção 13: descoberta e seleção visual).</summary>
public sealed partial class ImportFieldRow : ObservableObject
{
    private readonly MqttPayload _payload;

    public ImportFieldRow(MqttPayload payload, string path, string kind, string sample, string name, DataType type, IReadOnlyList<Option<DataType>> types)
    {
        _payload = payload;
        Path = path;
        Kind = kind;
        Sample = sample;
        _name = name;
        _selectedType = types.First(t => t.Value == type);
        UpdatePreview();
    }

    public string Path { get; }

    public string Kind { get; }

    public string Sample { get; }

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private Option<DataType> _selectedType;

    [ObservableProperty]
    private string? _unit;

    [ObservableProperty]
    private string _previewText = string.Empty;

    [ObservableProperty]
    private bool _previewOk;

    partial void OnSelectedTypeChanged(Option<DataType> value) => UpdatePreview();

    /// <summary>Converte o valor de exemplo com o mesmo decodificador do driver: o que aparece aqui é o que será lido.</summary>
    private void UpdatePreview()
    {
        var result = MqttPayloadDecoder.Extract(_payload, new MqttVariableSettings { JsonPath = Path }, SelectedType.Value);
        PreviewOk = result.Success && !result.Missing;
        PreviewText = result.Missing ? "campo ausente" : result.Error ?? Core.Mqtt.PublicationPayload.ValueText(result.Value);
    }
}

/// <summary>
/// Cria variáveis a partir de uma mensagem recebida no explorer: descobre os campos do JSON, mostra a conversão de cada um
/// e cadastra todas de uma vez (tudo ou nada). O payload é interpretado uma única vez aqui, como no driver.
/// </summary>
public sealed partial class MqttImportViewModel(DeviceService devices, VariableService variables) : ObservableObject, IEditorDialog
{
    private MqttPayload? _payload;
    private MqttSourceOption? _source;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE8F4";

    public string SaveText => "Criar variáveis";

    public string ResultMessage { get; private set; } = string.Empty;

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public ObservableCollection<ImportFieldRow> Fields { get; } = [];

    public ObservableCollection<Option<Guid?>> DeviceChoices { get; } = [];

    public ObservableCollection<Option<string?>> TimestampChoices { get; } = [];

    public IReadOnlyList<Option<DataType>> DataTypes { get; } =
        [.. new[] { DataType.Float64, DataType.Float32, DataType.Int32, DataType.Int64, DataType.UInt16, DataType.Boolean, DataType.String, DataType.DateTime }
            .Select(t => new Option<DataType>(t, t.ToString()))];

    [ObservableProperty]
    private string _windowTitle = "Criar variáveis a partir da mensagem";

    [ObservableProperty]
    private string _topic = string.Empty;

    [ObservableProperty]
    private string _sourceText = string.Empty;

    [ObservableProperty]
    private string _payloadSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewDevice))]
    private Option<Guid?>? _selectedDevice;

    [ObservableProperty]
    private string _newDeviceName = string.Empty;

    [ObservableProperty]
    private Option<string?>? _selectedTimestamp;

    [ObservableProperty]
    private string? _staleTimeoutMs;

    [ObservableProperty]
    private string? _group;

    [ObservableProperty]
    private string _selectionText = string.Empty;

    public bool IsNewDevice => SelectedDevice is { Value: null };

    public async Task InitializeAsync(MqttSourceOption source, string topic, string payload)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        Topic = topic;
        SourceText = source.Name;
        NewDeviceName = MqttTopic.SanitizeLevel(topic.Split('/').FirstOrDefault(l => l.Length > 0) ?? "MQTT") + " (MQTT)";
        Group = topic.Contains('/', StringComparison.Ordinal) ? topic[(topic.LastIndexOf('/') + 1)..] : null;

        foreach (var device in (await devices.ListAsync()).Where(d => d.Protocol == ProtocolType.Mqtt && MqttDeviceSettings.Read(d.ConnectionSettingsJson).ConnectionId == source.Id))
        {
            DeviceChoices.Add(new Option<Guid?>(device.Id, device.Name));
        }

        DeviceChoices.Add(new Option<Guid?>(null, "+ Novo dispositivo MQTT nesta fonte"));
        SelectedDevice = DeviceChoices[0];

        _payload = MqttPayload.Parse(payload);
        TimestampChoices.Add(new Option<string?>(null, "Horário de recebimento (padrão)"));
        if (_payload is { IsJson: true, Root: { } root })
        {
            PayloadSummary = "Payload JSON. Marque os campos que devem virar variáveis.";
            foreach (var field in JsonPath.DiscoverFields(root))
            {
                var type = field.Kind switch
                {
                    JsonValueKind.True or JsonValueKind.False => DataType.Boolean,
                    JsonValueKind.Number => DataType.Float64,
                    _ => DataType.String,
                };
                var looksLikeTime = IsTimestampName(field.Path);
                if (field.Kind is JsonValueKind.String or JsonValueKind.Number)
                {
                    TimestampChoices.Add(new Option<string?>(field.Path, $"{field.Path}  ({field.Sample})"));
                }

                var row = new ImportFieldRow(_payload, field.Path, KindText(field.Kind), field.Sample, field.SuggestedName, type, DataTypes)
                {
                    IsSelected = !looksLikeTime,
                };
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ImportFieldRow.IsSelected))
                    {
                        UpdateSelection();
                    }
                };
                Fields.Add(row);
            }
        }
        else
        {
            PayloadSummary = _payload.JsonError is null
                ? "Payload simples (não é JSON): uma variável com o conteúdo inteiro da mensagem."
                : $"Payload não é JSON válido ({_payload.JsonError}): será lido como valor simples.";
            var numeric = MqttPayloadDecoder.TryParseNumber(_payload.Text.Trim(), out _);
            Fields.Add(new ImportFieldRow(_payload, "$", "valor", _payload.Text.Length > 60 ? _payload.Text[..60] + "…" : _payload.Text,
                MqttTopic.SanitizeLevel(topic.Split('/')[^1]), numeric ? DataType.Float64 : DataType.String, DataTypes));
        }

        // Campo com cara de horário (ts, timestamp, time…) já vem escolhido; o usuário pode trocar.
        SelectedTimestamp = TimestampChoices.Skip(1).FirstOrDefault(c => c.Value is { } path && IsTimestampName(path)) ?? TimestampChoices[0];
        UpdateSelection();
    }

    private static bool IsTimestampName(string path)
    {
        var last = path[(path.LastIndexOfAny(['.', '[']) + 1)..].Trim('\'', ']').ToUpperInvariant();
        return last is "TS" or "TIMESTAMP" or "TIME" or "DATETIME" or "HORA" or "DATAHORA" or "DATA_HORA";
    }

    private static string KindText(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Number => "número",
        JsonValueKind.True or JsonValueKind.False => "booleano",
        JsonValueKind.String => "texto",
        JsonValueKind.Null => "nulo",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private void UpdateSelection()
    {
        var count = Fields.Count(f => f.IsSelected);
        SelectionText = $"{count} de {Fields.Count} campo(s) selecionado(s)";
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var f in Fields)
        {
            f.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var f in Fields)
        {
            f.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var selected = Fields.Where(f => f.IsSelected).ToList();
        if (selected.Count == 0)
        {
            ErrorList.Show(Errors, ["Selecione pelo menos um campo."]);
            return;
        }

        var p = new FormParser();
        var stale = p.OptionalInt(StaleTimeoutMs, "Limite sem atualização");
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        var deviceId = SelectedDevice?.Value;
        var deviceName = SelectedDevice?.Text;
        if (deviceId is null)
        {
            var device = new Device
            {
                Name = NewDeviceName,
                Protocol = ProtocolType.Mqtt,
                PollingIntervalMs = 10_000, // referência para STALE: 3 × 10 s sem mensagem
                Description = $"Criado pelo MQTT Explorer a partir do tópico {Topic}",
                ConnectionSettingsJson = new MqttDeviceSettings { ConnectionId = _source?.Id }.Write(),
            };
            var created = await devices.CreateAsync(device);
            if (created.IsFailure)
            {
                ErrorList.Show(Errors, ErrorList.Messages(created));
                return;
            }

            deviceId = created.Value.Id;
            deviceName = created.Value.Name;
            DeviceChoices.Insert(0, new Option<Guid?>(deviceId, deviceName));
            SelectedDevice = DeviceChoices[0]; // se as variáveis falharem, a nova tentativa usa o dispositivo já criado
        }

        var items = selected.Select(f =>
        {
            var type = f.SelectedType.Value;
            return new Variable
            {
                DeviceId = deviceId.Value,
                Name = f.Name.Trim(),
                Group = string.IsNullOrWhiteSpace(Group) ? null : Group.Trim(),
                DataType = type,
                Address = Topic,
                Unit = string.IsNullOrWhiteSpace(f.Unit) ? null : f.Unit.Trim(),
                Decimals = type.IsNumeric() ? 2 : 0,
                StaleTimeoutMs = stale,
                Description = f.Path == "$" ? $"Payload de {Topic}" : $"Campo {f.Path} de {Topic}",
                ProtocolSettingsJson = new MqttVariableSettings
                {
                    JsonPath = f.Path == "$" ? null : f.Path,
                    TimestampPath = SelectedTimestamp?.Value,
                }.Write(),
            };
        }).ToList();

        var result = await variables.CreateManyAsync(items);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        ReleasePayload();
        ResultMessage = string.Create(CultureInfo.CurrentCulture, $"{result.Value.Count} variável(is) criada(s) em \"{deviceName}\" (somente leitura). Os valores aparecem em Variáveis e Monitoramento.");
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel()
    {
        ReleasePayload();
        CloseRequested?.Invoke(this, false);
    }

    /// <summary>
    /// Devolve o buffer do JSON ao fechar. (O view model não é IDisposable de propósito: o contêiner de DI
    /// guardaria referência a cada instância transitória descartável até o fim do processo.)
    /// </summary>
    private void ReleasePayload()
    {
        _payload?.Dispose();
        _payload = null;
    }
}
