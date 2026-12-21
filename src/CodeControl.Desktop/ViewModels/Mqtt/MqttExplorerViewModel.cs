using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodeControl.Application.Configuration;
using CodeControl.Application.Mqtt;
using CodeControl.Contracts;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

/// <summary>Nó da árvore de tópicos. Um nível pode ser só caminho (sem mensagem própria) ou um tópico com mensagens.</summary>
public sealed partial class TopicNode(string name, string path) : ObservableObject
{
    public string Name { get; } = name;

    /// <summary>Tópico completo deste nível (ex.: fabrica/linha1/temperatura).</summary>
    public string Path { get; } = path;

    public ObservableCollection<TopicNode> Children { get; } = [];

    [ObservableProperty]
    private bool _hasMessage;

    [ObservableProperty]
    private string _preview = string.Empty;

    [ObservableProperty]
    private string _countText = string.Empty;

    [ObservableProperty]
    private bool _retained;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;

    public long LastCount { get; set; }

    internal void InsertSorted(TopicNode child)
    {
        var index = 0;
        while (index < Children.Count && string.CompareOrdinal(Children[index].Name, child.Name) < 0)
        {
            index++;
        }

        Children.Insert(index, child);
    }
}

public sealed record ExplorerMessageRow(string Time, string Size, string Flags, string Preview, MqttExplorerMessage Message);

/// <summary>
/// MQTT Explorer (seção 11): árvore de tópicos do broker interno ou de um broker externo, payload formatado,
/// histórico curto, publicação manual autorizada e criação de variáveis direto de uma mensagem recebida.
/// </summary>
public sealed partial class MqttExplorerViewModel : DocumentViewModel, IDisposable
{
    public const int MaxTopics = 2000;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IMqttRuntime _mqtt;
    private readonly MqttConfigurationService _config;
    private readonly MqttOperationsService _operations;
    private readonly IDialogService _dialogs;
    private readonly CatalogRefresh _refresh;
    private readonly Poller _poller = new(TimeSpan.FromSeconds(1));
    private readonly Dictionary<string, TopicNode> _nodes = new(StringComparer.Ordinal);
    private string? _appliedSearch;

    public MqttExplorerViewModel(
        IMqttRuntime mqtt, MqttConfigurationService config, MqttOperationsService operations, IDialogService dialogs, IConfigurationChangeNotifier notifier)
        : base("mqtt-explorer", "MQTT Explorer", "\uE71D")
    {
        _mqtt = mqtt;
        _config = config;
        _operations = operations;
        _dialogs = dialogs;
        _refresh = new CatalogRefresh(notifier, LoadSourcesAsync);
    }

    public ObservableCollection<MqttSourceOption> Sources { get; } = [];

    public ObservableCollection<TopicNode> Roots { get; } = [];

    public ObservableCollection<ExplorerMessageRow> History { get; } = [];

    public IReadOnlyList<Option<int>> QosOptions { get; } = QosChoices.All;

    [ObservableProperty]
    private MqttSourceOption? _selectedSource;

    [ObservableProperty]
    private string? _search;

    [ObservableProperty]
    private string _sourceStatus = "—";

    [ObservableProperty]
    private bool _sourceActive;

    [ObservableProperty]
    private string _totalsText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(CreateVariablesCommand), nameof(UseSelectedTopicCommand))]
    private TopicNode? _selectedNode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    [NotifyCanExecuteChangedFor(nameof(CreateVariablesCommand))]
    private ExplorerMessageRow? _selectedMessage;

    [ObservableProperty]
    private string _payloadText = string.Empty;

    [ObservableProperty]
    private string _payloadKind = string.Empty;

    [ObservableProperty]
    private string _messageDetails = string.Empty;

    [ObservableProperty]
    private string _publishTopic = "datahub/teste";

    [ObservableProperty]
    private string _publishPayload = "{\"valor\": 1}";

    [ObservableProperty]
    private Option<int>? _publishQos;

    [ObservableProperty]
    private bool _publishRetain;

    [ObservableProperty]
    private string? _publishResult;

    [ObservableProperty]
    private bool? _publishSuccess;

    public bool HasSelection => SelectedNode is not null;

    public bool HasMessage => SelectedMessage is not null;

    public bool IsEmpty => Roots.Count == 0;

    protected override async Task LoadAsync()
    {
        PublishQos = QosOptions[1];
        await LoadSourcesAsync();
    }

    public override void Refresh() => _poller.Tick(PollAsync, ex =>
    {
        SourceActive = false;
        SourceStatus = $"Falha ao consultar o motor: {ex.Message}";
    });

    public override void Close() => Dispose();

    public void Dispose() => _refresh.Dispose();

    private async Task LoadSourcesAsync()
    {
        var selected = SelectedSource?.Id;
        Sources.Clear();
        Sources.Add(new MqttSourceOption(null, "Broker interno do DataHub"));
        foreach (var connection in await _config.ListConnectionsAsync())
        {
            if (connection.Enabled)
            {
                Sources.Add(new MqttSourceOption(connection.Id, $"{connection.Name} ({connection.Endpoint})"));
            }
        }

        SelectedSource = Sources.FirstOrDefault(s => s.Id == selected) ?? Sources[0];
    }

    partial void OnSelectedSourceChanged(MqttSourceOption? value)
    {
        ClearTree();
        _poller.Reset();
    }

    partial void OnSearchChanged(string? value) => _poller.Reset();

    partial void OnSelectedNodeChanged(TopicNode? value)
    {
        History.Clear();
        SelectedMessage = null;
        if (value is not null)
        {
            _ = LoadHistoryAsync(value.Path, selectNewest: true);
        }
    }

    partial void OnSelectedMessageChanged(ExplorerMessageRow? value)
    {
        if (value is null)
        {
            PayloadText = string.Empty;
            PayloadKind = string.Empty;
            MessageDetails = string.Empty;
            return;
        }

        var m = value.Message;
        (PayloadText, PayloadKind) = Format(m);
        MessageDetails = $"QoS {m.Qos} · {(m.Retain ? "retida" : "não retida")} · {MqttFormat.Bytes(m.Size)}{(m.Truncated ? " (exibição truncada)" : string.Empty)} · recebida {m.ReceivedAt.ToLocalTime():dd/MM/yyyy HH:mm:ss.fff}{(m.Origin is null ? string.Empty : " · origem " + m.Origin)}";
    }

    private static (string Text, string Kind) Format(MqttExplorerMessage m)
    {
        if (m.IsBinary)
        {
            return (m.Payload, "Binário (hexadecimal)");
        }

        if (m.Payload.Length == 0)
        {
            return ("(vazio)", "Vazio");
        }

        var trimmed = m.Payload.TrimStart();
        if (!m.Truncated && trimmed.Length > 0 && trimmed[0] is '{' or '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Payload);
                return (JsonSerializer.Serialize(doc.RootElement, Indented), "JSON");
            }
            catch (JsonException)
            {
                return (m.Payload, "Texto (JSON inválido)");
            }
        }

        return (m.Payload, "Texto");
    }

    private void ClearTree()
    {
        Roots.Clear();
        _nodes.Clear();
        History.Clear();
        SelectedNode = null;
        OnPropertyChanged(nameof(IsEmpty));
    }

    private async Task PollAsync()
    {
        var source = SelectedSource;
        if (source is null)
        {
            return;
        }

        var search = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();
        var snapshot = await _mqtt.GetExplorerTopicsAsync(source.Id, search, MaxTopics);
        if (source != SelectedSource)
        {
            return; // trocou de fonte durante a consulta
        }

        if (search != _appliedSearch)
        {
            _appliedSearch = search;
            ClearTree();
        }

        SourceActive = snapshot.Active;
        SourceStatus = snapshot.Error is { } error ? error
            : snapshot.Active ? source.IsInternal ? "Recebendo mensagens do broker interno" : "Assinando # neste broker (desliga após 3 min sem uso desta tela)"
            : source.IsInternal ? "Broker interno desabilitado ou parado" : "Conectando…";
        TotalsText = $"{MqttFormat.Count(snapshot.TotalTopics)} tópico(s) · {MqttFormat.Count(snapshot.TotalMessages)} mensagem(ns)" +
                     (snapshot.Topics.Count < snapshot.TotalTopics && search is null ? $" · exibindo {snapshot.Topics.Count}" : string.Empty);

        foreach (var topic in snapshot.Topics)
        {
            var node = Ensure(topic.Topic);
            node.HasMessage = true;
            node.Retained = topic.Retained;
            node.Preview = topic.Preview;
            node.CountText = MqttFormat.Count(topic.MessageCount);
            if (node == SelectedNode && node.LastCount != topic.MessageCount)
            {
                node.LastCount = topic.MessageCount;
                await LoadHistoryAsync(node.Path, selectNewest: SelectedMessage is null || SelectedMessage == History.FirstOrDefault());
            }

            node.LastCount = topic.MessageCount;
        }

        OnPropertyChanged(nameof(IsEmpty));
    }

    private TopicNode Ensure(string topic)
    {
        if (_nodes.TryGetValue(topic, out var existing))
        {
            return existing;
        }

        var levels = topic.Split('/');
        TopicNode? parent = null;
        for (var i = 0; i < levels.Length; i++)
        {
            var path = string.Join('/', levels, 0, i + 1);
            if (!_nodes.TryGetValue(path, out var node))
            {
                node = new TopicNode(levels[i].Length == 0 ? "(vazio)" : levels[i], path) { IsExpanded = i == 0 && Roots.Count < 8 };
                _nodes[path] = node;
                if (parent is null)
                {
                    InsertRoot(node);
                }
                else
                {
                    parent.InsertSorted(node);
                }
            }

            parent = node;
        }

        return parent!;
    }

    private void InsertRoot(TopicNode node)
    {
        var index = 0;
        while (index < Roots.Count && string.CompareOrdinal(Roots[index].Name, node.Name) < 0)
        {
            index++;
        }

        Roots.Insert(index, node);
    }

    private async Task LoadHistoryAsync(string topic, bool selectNewest)
    {
        if (SelectedSource is not { } source)
        {
            return;
        }

        var messages = await _mqtt.GetExplorerHistoryAsync(source.Id, topic);
        if (SelectedNode?.Path != topic)
        {
            return;
        }

        var previous = SelectedMessage?.Message;
        MqttFormat.Sync(History, [.. messages.Select(m => new ExplorerMessageRow(
            m.ReceivedAt.ToLocalTime().ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.CurrentCulture),
            MqttFormat.Bytes(m.Size),
            $"QoS {m.Qos}{(m.Retain ? " · R" : string.Empty)}",
            m.Payload.Length > 120 ? m.Payload[..120] + "…" : m.Payload,
            m))]);
        SelectedMessage = selectNewest ? History.FirstOrDefault() : History.FirstOrDefault(h => h.Message == previous) ?? History.FirstOrDefault();
    }

    [RelayCommand]
    private void ExpandAll() => SetExpanded(Roots, true);

    [RelayCommand]
    private void CollapseAll() => SetExpanded(Roots, false);

    private static void SetExpanded(IEnumerable<TopicNode> nodes, bool expanded)
    {
        foreach (var node in nodes)
        {
            node.IsExpanded = expanded;
            SetExpanded(node.Children, expanded);
        }
    }

    [RelayCommand]
    private void ClearView()
    {
        ClearTree();
        _poller.Reset();
    }

    [RelayCommand]
    private void CopyPayload()
    {
        if (PayloadText.Length > 0)
        {
            PublishResult = _dialogs.CopyText(PayloadText) ? "Payload copiado." : "Área de transferência ocupada. Tente de novo.";
            PublishSuccess = null;
        }
    }

    private bool CanUseTopic() => SelectedNode is not null;

    [RelayCommand(CanExecute = nameof(CanUseTopic))]
    private void UseSelectedTopic()
    {
        if (SelectedNode is { } node)
        {
            PublishTopic = node.Path;
            if (SelectedMessage is { Message.IsBinary: false, Message.Truncated: false } m)
            {
                PublishPayload = m.Message.Payload;
            }
        }
    }

    [RelayCommand]
    private async Task PublishAsync()
    {
        if (SelectedSource is not { } source)
        {
            return;
        }

        var topic = PublishTopic?.Trim() ?? string.Empty;
        if (!_dialogs.Confirm("Publicar mensagem MQTT",
                $"Publicar em \"{topic}\" no {(source.IsInternal ? "broker interno" : source.Name)}?\n\nQoS {PublishQos?.Value ?? 1}{(PublishRetain ? ", retida (fica guardada no broker para novos assinantes)" : string.Empty)}.\n\n" +
                "Equipamentos que assinam este tópico podem agir com esta mensagem. A publicação fica registrada na auditoria.",
                "Publicar", danger: true))
        {
            return;
        }

        var result = await _operations.PublishAsync(new MqttPublishRequest(source.Id, topic, PublishPayload ?? string.Empty, PublishQos?.Value ?? 1, PublishRetain));
        if (result.IsFailure)
        {
            PublishSuccess = false;
            PublishResult = string.Join(" ", ErrorList.Messages(result));
            return;
        }

        PublishSuccess = result.Value.Success;
        PublishResult = $"{DateTime.Now:HH:mm:ss} · {result.Value.Message}";
        _poller.Reset();
    }

    private bool CanCreateVariables() => SelectedNode is { HasMessage: true } && SelectedMessage is { Message.IsBinary: false };

    [RelayCommand(CanExecute = nameof(CanCreateVariables))]
    private async Task CreateVariablesAsync()
    {
        if (SelectedSource is not { } source || SelectedNode is not { } node || SelectedMessage is not { } message)
        {
            return;
        }

        var created = await _dialogs.EditAsync<MqttImportViewModel>(vm => vm.InitializeAsync(source, node.Path, message.Message.Payload), 980, 760);
        if (created is not null)
        {
            PublishSuccess = true;
            PublishResult = created.ResultMessage;
        }
    }
}
