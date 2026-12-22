using System.Collections.ObjectModel;
using CodeControl.Application.Configuration;
using CodeControl.Application.Mqtt;
using CodeControl.Contracts;
using CodeControl.Core.Mqtt;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

public sealed record ConnectionRow(
    Guid Id, string Name, string Endpoint, string Options, bool Enabled, bool Connected, string StateText, string Users,
    string Messages, string Since, string LastError, MqttConnection Connection);

public sealed record PublicationRow(
    Guid Id, string Name, string Target, string Topic, string Mode, string Variables, bool Enabled, bool Active, string StateText,
    string Published, string Failed, string LastPublished, string LastError, MqttPublication Publication);

/// <summary>
/// Comunicação MQTT: conexões com brokers externos (compartilhadas por dispositivos e republicações) e
/// republicações (gateway). O estado vem do motor; o cadastro, do banco de configurações.
/// </summary>
public sealed partial class CommunicationViewModel : DocumentViewModel, IDisposable
{
    private readonly IMqttRuntime _mqtt;
    private readonly MqttConfigurationService _config;
    private readonly IDialogService _dialogs;
    private readonly CatalogRefresh _refresh;
    private readonly Poller _poller = new(TimeSpan.FromSeconds(1));
    private IReadOnlyList<MqttConnection> _connections = [];
    private IReadOnlyList<MqttPublication> _publications = [];
    private Dictionary<Guid, MqttConnectionStatus> _connectionStates = [];
    private Dictionary<Guid, MqttPublicationStatus> _publicationStates = [];

    public CommunicationViewModel(IMqttRuntime mqtt, MqttConfigurationService config, IDialogService dialogs, IConfigurationChangeNotifier notifier)
        : base("communication", "Comunicação", "\uE839")
    {
        _mqtt = mqtt;
        _config = config;
        _dialogs = dialogs;
        _refresh = new CatalogRefresh(notifier, ReloadAsync);
    }

    public ObservableCollection<ConnectionRow> Connections { get; } = [];

    public ObservableCollection<PublicationRow> Publications { get; } = [];

    [ObservableProperty]
    private string? _testResult;

    [ObservableProperty]
    private bool? _testSuccess;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private string? _statusError;

    public bool HasNoConnections => Connections.Count == 0;

    public bool HasNoPublications => Publications.Count == 0;

    protected override Task LoadAsync() => ReloadAsync();

    public override void Refresh() => _poller.Tick(PollAsync, ex => StatusError = $"Falha ao consultar o motor: {ex.Message}");

    public override void Close() => Dispose();

    public void Dispose() => _refresh.Dispose();

    private async Task ReloadAsync()
    {
        _connections = await _config.ListConnectionsAsync();
        _publications = await _config.ListPublicationsAsync();
        Rebuild();
        _poller.Reset();
    }

    private async Task PollAsync()
    {
        _connectionStates = (await _mqtt.GetConnectionStatusesAsync()).ToDictionary(s => s.ConnectionId);
        _publicationStates = (await _mqtt.GetPublicationStatusesAsync()).ToDictionary(s => s.PublicationId);
        StatusError = null;
        Rebuild();
    }

    private void Rebuild()
    {
        var names = _connections.ToDictionary(c => c.Id, c => c.Name);
        MqttFormat.Sync(Connections, [.. _connections.Select(c =>
        {
            _connectionStates.TryGetValue(c.Id, out var s);
            var state = !c.Enabled ? "Desabilitada" : s is null ? "Aguardando o motor" : s.Connected ? "Conectada" : s.Users == 0 ? "Sem uso" : "Desconectada";
            return new ConnectionRow(
                c.Id, c.Name, c.Endpoint,
                $"{(c.ProtocolVersion == MqttProtocolVersion.V500 ? "MQTT 5" : "MQTT 3.1.1")} · QoS {c.Qos}{(c.UserName is null ? string.Empty : " · " + c.UserName)}",
                c.Enabled, s?.Connected == true, state,
                s is null ? "—" : s.Users.ToString(System.Globalization.CultureInfo.CurrentCulture),
                s is null ? "—" : $"{MqttFormat.Count(s.MessagesIn)} / {MqttFormat.Count(s.MessagesOut)}",
                s?.ConnectedSince is { } since ? MqttFormat.Ago(since) : s?.ReconnectAttempts > 0 ? $"{s.ReconnectAttempts} tentativa(s)" : "—",
                s?.LastError ?? string.Empty, c);
        })]);

        MqttFormat.Sync(Publications, [.. _publications.Select(p =>
        {
            _publicationStates.TryGetValue(p.Id, out var s);
            var state = !p.Enabled ? "Desabilitada" : s is null ? "Aguardando o motor" : s.Active ? "Publicando" : "Inativa";
            var target = p.ConnectionId is { } id ? names.GetValueOrDefault(id, "(conexão excluída)") : "Broker interno";
            var mode = p.Trigger switch
            {
                PublicationTrigger.Interval => $"A cada {p.IntervalMs} ms",
                PublicationTrigger.IntervalAndChange => $"Mudança + a cada {p.IntervalMs} ms",
                _ => $"Na mudança (mín. {p.IntervalMs} ms)",
            };
            var format = p.Format switch
            {
                PublicationPayloadFormat.Value => "valor",
                PublicationPayloadFormat.GroupedJson => "JSON agrupado",
                PublicationPayloadFormat.Template => "template",
                _ => "JSON",
            };
            return new PublicationRow(
                p.Id, p.Name, target, p.TopicTemplate, $"{mode} · {format} · QoS {p.Qos}{(p.Retain ? " · retida" : string.Empty)}",
                p.VariableIds.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), p.Enabled, s?.Active == true, state,
                s is null ? "—" : MqttFormat.Count(s.Published),
                s is null ? "—" : $"{MqttFormat.Count(s.Failed)} falha(s) · {MqttFormat.Count(s.Skipped)} ignorada(s)",
                MqttFormat.Ago(s?.LastPublished), s?.LastError ?? string.Empty, p);
        })]);

        var connected = Connections.Count(c => c.Connected);
        SummaryText = $"{_connections.Count} conexão(ões) externa(s), {connected} conectada(s) · {_publications.Count} republicação(ões), {Publications.Count(p => p.Active)} ativa(s)";
        OnPropertyChanged(nameof(HasNoConnections));
        OnPropertyChanged(nameof(HasNoPublications));
    }

    [RelayCommand]
    private async Task NewConnectionAsync()
    {
        if (await _dialogs.EditAsync<MqttConnectionEditorViewModel>(vm => vm.InitializeAsync(null), 760, 720) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditConnectionAsync(ConnectionRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<MqttConnectionEditorViewModel>(vm => vm.InitializeAsync(row.Connection), 760, 720) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync(ConnectionRow? row)
    {
        if (row is null)
        {
            return;
        }

        TestSuccess = null;
        TestResult = $"Testando {row.Name} ({row.Endpoint})…";
        try
        {
            var result = await _mqtt.TestConnectionAsync(row.Id);
            TestSuccess = result.Success;
            TestResult = $"{row.Name}: {result.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TestSuccess = false;
            TestResult = $"{row.Name}: falha ao testar — {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteConnectionAsync(ConnectionRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir conexão MQTT", $"Excluir a conexão \"{row.Name}\" ({row.Endpoint})?", "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.DeleteConnectionAsync(row.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir conexão MQTT", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task NewPublicationAsync()
    {
        if (await _dialogs.EditAsync<MqttPublicationEditorViewModel>(vm => vm.InitializeAsync(null), 900, 780) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditPublicationAsync(PublicationRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<MqttPublicationEditorViewModel>(vm => vm.InitializeAsync(row.Publication), 900, 780) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task TogglePublicationAsync(PublicationRow? row)
    {
        if (row is null)
        {
            return;
        }

        var p = row.Publication;
        var copy = new MqttPublication
        {
            Id = p.Id, Name = p.Name, ConnectionId = p.ConnectionId, VariableIds = p.VariableIds, TopicTemplate = p.TopicTemplate, Qos = p.Qos,
            Retain = p.Retain, Trigger = p.Trigger, IntervalMs = p.IntervalMs, Format = p.Format, Template = p.Template,
            PublishBadQuality = p.PublishBadQuality, BufferOffline = p.BufferOffline, Enabled = !p.Enabled,
        };
        var result = await _config.SavePublicationAsync(copy);
        if (result.IsFailure)
        {
            _dialogs.ShowError(copy.Enabled ? "Habilitar republicação" : "Desabilitar republicação", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeletePublicationAsync(PublicationRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir republicação", $"Excluir a republicação \"{row.Name}\"? As variáveis deixam de ser publicadas em {row.Target}.", "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.DeletePublicationAsync(row.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir republicação", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        await ReloadAsync();
    }
}
