using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CodeControl.Application.Configuration;
using CodeControl.Application.Mqtt;
using CodeControl.Contracts;
using CodeControl.Core.Mqtt;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

public sealed record BrokerClientRow(
    string ClientId, string RemoteAddress, string UserName, string Protocol, string ConnectedAt, string ConnectedFor,
    string LastActivity, string Messages, string Traffic);

public sealed record BrokerUserRow(string UserName, bool Enabled, string StateText, string PermissionsText, MqttBrokerUser User);

public sealed record BrokerErrorRow(string Time, string Message);

/// <summary>Interface de rede deste computador com um IPv4 (para escolher onde o broker escuta).</summary>
public sealed record NetworkInterfaceRow(string Name, string Address, string Kind);

/// <summary>
/// Tela do broker MQTT interno (seção 11): estado em tempo real, endereço para os clientes, clientes conectados,
/// configuração e usuários. Os números vêm do motor (serviço ou integrado); nada é estimado aqui.
/// </summary>
public sealed partial class MqttBrokerViewModel : DocumentViewModel, IDisposable
{
    private readonly IMqttRuntime _mqtt;
    private readonly MqttConfigurationService _config;
    private readonly MqttOperationsService _operations;
    private readonly IDialogService _dialogs;
    private readonly CatalogRefresh _refresh;
    private readonly Poller _poller = new(TimeSpan.FromSeconds(1));
    private MqttBrokerSettings _settings = new();

    public MqttBrokerViewModel(
        IMqttRuntime mqtt, MqttConfigurationService config, MqttOperationsService operations, IDialogService dialogs, IConfigurationChangeNotifier notifier)
        : base("mqtt", "Broker MQTT", "\uE753")
    {
        _mqtt = mqtt;
        _config = config;
        _operations = operations;
        _dialogs = dialogs;
        _refresh = new CatalogRefresh(notifier, LoadSettingsAsync);
    }

    public ObservableCollection<BrokerClientRow> Clients { get; } = [];

    public ObservableCollection<BrokerUserRow> Users { get; } = [];

    public ObservableCollection<BrokerErrorRow> RecentErrors { get; } = [];

    public ObservableCollection<NetworkInterfaceRow> Interfaces { get; } = [];

    /// <summary>Endereços de escuta possíveis: só este computador, todas as interfaces ou o IP de uma interface.</summary>
    public ObservableCollection<Option<string>> ListenOptions { get; } = [];

    public ObservableCollection<string> Errors { get; } = [];

    // ---------- Estado (atualizado pelo motor) ----------

    [ObservableProperty]
    private string _statusText = "Consultando…";

    [ObservableProperty]
    private string _statusDetail = string.Empty;

    /// <summary>"running", "stopped", "disabled" ou "error": usado só para a cor do indicador.</summary>
    [ObservableProperty]
    private string _statusKind = "stopped";

    [ObservableProperty]
    private string _addressText = "—";

    [ObservableProperty]
    private string? _tlsAddressText;

    [ObservableProperty]
    private string _clientsText = "0";

    [ObservableProperty]
    private string _rateInText = "0/s";

    [ObservableProperty]
    private string _rateOutText = "0/s";

    [ObservableProperty]
    private string _topicsText = "0";

    [ObservableProperty]
    private string _trafficText = "—";

    [ObservableProperty]
    private string _totalsText = "—";

    [ObservableProperty]
    private string _rejectedText = "0";

    [ObservableProperty]
    private string _uptimeText = "—";

    [ObservableProperty]
    private string _securityText = string.Empty;

    [ObservableProperty]
    private bool _exposedWarning;

    [ObservableProperty]
    private string? _copyFeedback;

    // ---------- Configuração (formulário) ----------

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExposed))]
    private Option<string>? _selectedListen;

    [ObservableProperty]
    private string _port = "1883";

    [ObservableProperty]
    private bool _tlsEnabled;

    [ObservableProperty]
    private string _tlsPort = "8883";

    [ObservableProperty]
    private string? _tlsCertificatePath;

    [ObservableProperty]
    private string? _tlsCertificatePassword;

    [ObservableProperty]
    private bool _hasTlsPassword;

    [ObservableProperty]
    private bool _disablePlainPort;

    [ObservableProperty]
    private bool _allowAnonymous;

    [ObservableProperty]
    private string _maxConnections = "100";

    [ObservableProperty]
    private string _maxPayloadKb = "256";

    [ObservableProperty]
    private bool _retainEnabled = true;

    [ObservableProperty]
    private bool _persistentSessions = true;

    [ObservableProperty]
    private string? _saveResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private bool _isSaving;

    public bool IsExposed => SelectedListen?.Value is { } v && v != MqttBrokerSettings.Loopback;

    protected override async Task LoadAsync()
    {
        LoadInterfaces();
        await LoadSettingsAsync();
    }

    public override void Refresh() => _poller.Tick(PollAsync, ex => StatusDetail = $"Falha ao consultar o broker: {ex.Message}");

    public override void Close() => Dispose();

    public void Dispose() => _refresh.Dispose();

    private async Task PollAsync()
    {
        var status = await _mqtt.GetBrokerStatusAsync();
        var clients = status.Running ? await _mqtt.GetBrokerClientsAsync() : [];
        Apply(status);
        var now = DateTimeOffset.UtcNow;
        MqttFormat.Sync(Clients, [.. clients.OrderBy(c => c.ConnectedAt).Select(c => new BrokerClientRow(
            c.ClientId,
            c.RemoteAddress ?? "—",
            c.UserName ?? "(anônimo)",
            c.ProtocolVersion,
            MqttFormat.Time(c.ConnectedAt),
            MqttFormat.Duration(now - c.ConnectedAt),
            MqttFormat.Ago(c.LastActivity),
            $"{MqttFormat.Count(c.MessagesReceived)} / {MqttFormat.Count(c.MessagesSent)}",
            $"{MqttFormat.Bytes(c.BytesReceived)} / {MqttFormat.Bytes(c.BytesSent)}"))]);
    }

    private void Apply(MqttBrokerStatus s)
    {
        (StatusKind, StatusText) = s switch
        {
            { Running: true } => ("running", "Em execução"),
            { Enabled: false } => ("disabled", "Desabilitado"),
            _ => ("error", "Parado"),
        };
        StatusDetail = s switch
        {
            { Running: true, StartedAt: { } started } => $"Desde {MqttFormat.Time(started)}",
            { Enabled: false } => "Habilite o broker na configuração ao lado para aceitar clientes.",
            _ => s.RecentErrors.Count > 0 ? s.RecentErrors[^1].Message : "O broker está habilitado, mas não iniciou.",
        };

        var host = s.ListenAddress == MqttBrokerSettings.AllInterfaces
            ? Interfaces.FirstOrDefault(i => i.Kind != "Loopback")?.Address ?? "127.0.0.1"
            : string.IsNullOrEmpty(s.ListenAddress) ? "127.0.0.1" : s.ListenAddress;
        AddressText = s.PlainPortEnabled || !s.TlsEnabled ? $"mqtt://{host}:{s.Port}" : "(porta sem TLS desligada)";
        TlsAddressText = s.TlsEnabled ? $"mqtts://{host}:{s.TlsPort}" : null;
        ClientsText = $"{s.ConnectedClients} / {s.MaxConnections}";
        RateInText = MqttFormat.Rate(s.MessagesInPerSecond);
        RateOutText = MqttFormat.Rate(s.MessagesOutPerSecond);
        TopicsText = MqttFormat.Count(s.TopicCount);
        TrafficText = $"{MqttFormat.Bytes(s.BytesIn)} recebidos · {MqttFormat.Bytes(s.BytesOut)} enviados";
        TotalsText = $"{MqttFormat.Count(s.MessagesIn)} recebidas · {MqttFormat.Count(s.MessagesOut)} entregues";
        RejectedText = $"{MqttFormat.Count(s.RejectedConnections)} conexões recusadas · {MqttFormat.Count(s.DroppedMessages)} mensagens descartadas";
        UptimeText = s.StartedAt is { } at && s.Running ? MqttFormat.Duration(DateTimeOffset.UtcNow - at) : "—";
        SecurityText = $"{s.UserCount} usuário(s) · anônimo {(s.AllowAnonymous ? "PERMITIDO" : "bloqueado")}";
        ExposedWarning = s.Running && s.ListenAddress != MqttBrokerSettings.Loopback && !s.TlsEnabled;
        MqttFormat.Sync(RecentErrors, [.. s.RecentErrors.Reverse().Select(e => new BrokerErrorRow(MqttFormat.Time(e.Timestamp), e.Message))]);
    }

    private void LoadInterfaces()
    {
        Interfaces.Clear();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                foreach (var address in nic.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    Interfaces.Add(new NetworkInterfaceRow(
                        nic.Name, address.Address.ToString(), nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ? "Loopback" : KindText(nic.NetworkInterfaceType)));
                }
            }
        }
        catch (NetworkInformationException ex)
        {
            Errors.Add($"Não foi possível listar as interfaces de rede: {ex.Message}");
        }

        ListenOptions.Clear();
        ListenOptions.Add(new Option<string>(MqttBrokerSettings.Loopback, "127.0.0.1 — somente este computador (recomendado)"));
        foreach (var nic in Interfaces.Where(i => i.Kind != "Loopback"))
        {
            ListenOptions.Add(new Option<string>(nic.Address, $"{nic.Address} — {nic.Name}"));
        }

        ListenOptions.Add(new Option<string>(MqttBrokerSettings.AllInterfaces, "0.0.0.0 — todas as interfaces de rede"));
    }

    private static string KindText(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "Ethernet",
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Tunnel => "Túnel/VPN",
        _ => type.ToString(),
    };

    private async Task LoadSettingsAsync()
    {
        _settings = await _config.GetBrokerSettingsAsync();
        var s = _settings;
        Enabled = s.Enabled;
        if (ListenOptions.FirstOrDefault(o => o.Value == s.ListenAddress) is not { } listen)
        {
            listen = new Option<string>(s.ListenAddress, $"{s.ListenAddress} — interface não encontrada neste computador");
            ListenOptions.Add(listen);
        }

        SelectedListen = listen;
        Port = s.Port.ToString(CultureInfo.CurrentCulture);
        TlsEnabled = s.TlsEnabled;
        TlsPort = s.TlsPort.ToString(CultureInfo.CurrentCulture);
        TlsCertificatePath = s.TlsCertificatePath;
        TlsCertificatePassword = null;
        HasTlsPassword = s.ProtectedTlsCertificatePassword is not null;
        DisablePlainPort = s.DisablePlainPort;
        AllowAnonymous = s.AllowAnonymous;
        MaxConnections = s.MaxConnections.ToString(CultureInfo.CurrentCulture);
        MaxPayloadKb = (s.MaxPayloadBytes / 1024).ToString(CultureInfo.CurrentCulture);
        RetainEnabled = s.RetainEnabled;
        PersistentSessions = s.PersistentSessions;
        MqttFormat.Sync(Users, [.. s.Users.OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase).Select(u => new BrokerUserRow(
            u.UserName, u.Enabled, u.Enabled ? "Ativo" : "Inativo",
            string.Join("  ·  ", u.Permissions.Select(p => $"{p.Filter} ({Access(p)})")), u))]);
    }

    private static string Access(MqttTopicPermission p) => (p.CanPublish, p.CanSubscribe) switch
    {
        (true, true) => "publicar e assinar",
        (true, false) => "publicar",
        (false, true) => "assinar",
        _ => "sem acesso",
    };

    private bool CanSave() => !IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveSettingsAsync()
    {
        SaveResult = null;
        var p = new FormParser();
        var next = _settings with
        {
            Enabled = Enabled,
            ListenAddress = SelectedListen?.Value ?? MqttBrokerSettings.Loopback,
            Port = p.Int(Port, "Porta"),
            TlsEnabled = TlsEnabled,
            TlsPort = p.Int(TlsPort, "Porta TLS"),
            TlsCertificatePath = TlsCertificatePath,
            DisablePlainPort = DisablePlainPort,
            AllowAnonymous = AllowAnonymous,
            MaxConnections = p.Int(MaxConnections, "Limite de conexões"),
            MaxPayloadBytes = p.Int(MaxPayloadKb, "Tamanho máximo de mensagem") * 1024,
            RetainEnabled = RetainEnabled,
            PersistentSessions = PersistentSessions,
        };
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        // Expor o broker na rede ou aceitar anônimos são decisões explícitas (seção 11): confirmação dedicada.
        if (next.Enabled && next.ExposedToNetwork && (!_settings.ExposedToNetwork || !_settings.Enabled) &&
            !_dialogs.Confirm("Expor o broker na rede",
                $"O broker vai aceitar conexões de outros computadores pelo endereço {next.ListenAddress}:{next.Port}.\n\n" +
                (next.TlsEnabled ? string.Empty : "A porta sem TLS transmite usuário, senha e dados sem criptografia. Prefira habilitar TLS.\n\n") +
                "Confirme que o firewall e a rede estão preparados.", "Expor na rede", danger: true))
        {
            return;
        }

        if (next.AllowAnonymous && !_settings.AllowAnonymous &&
            !_dialogs.Confirm("Permitir acesso anônimo",
                "Clientes sem usuário e senha poderão conectar e assinar tópicos (sem permissão de publicar).\n\nUse apenas em redes isoladas.",
                "Permitir anônimo", danger: true))
        {
            return;
        }

        IsSaving = true;
        try
        {
            var password = TlsCertificatePassword is { Length: > 0 } pw ? SecretUpdate.Set(pw) : SecretUpdate.Keep;
            var result = await _config.SaveBrokerSettingsAsync(next, password);
            if (result.IsFailure)
            {
                ErrorList.Show(Errors, ErrorList.Messages(result));
                return;
            }

            Errors.Clear();
            await LoadSettingsAsync();
            _poller.Reset();
            SaveResult = $"Configuração salva às {DateTime.Now:HH:mm:ss}. O broker é reiniciado só se algo da escuta mudou.";
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private async Task ClearTlsPasswordAsync()
    {
        var result = await _config.SaveBrokerSettingsAsync(_settings, SecretUpdate.Clear);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        await LoadSettingsAsync();
        SaveResult = "Senha do certificado removida.";
    }

    [RelayCommand]
    private void CopyAddress(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.StartsWith('('))
        {
            return;
        }

        CopyFeedback = _dialogs.CopyText(address) ? $"Copiado: {address}" : "Área de transferência ocupada por outro programa. Tente de novo.";
    }

    [RelayCommand]
    private async Task AddUserAsync()
    {
        if (await _dialogs.EditAsync<MqttBrokerUserEditorViewModel>(vm => vm.InitializeAsync(null), 640, 600) is not null)
        {
            await LoadSettingsAsync();
        }
    }

    [RelayCommand]
    private async Task EditUserAsync(BrokerUserRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<MqttBrokerUserEditorViewModel>(vm => vm.InitializeAsync(row.User), 640, 600) is not null)
        {
            await LoadSettingsAsync();
        }
    }

    [RelayCommand]
    private async Task RemoveUserAsync(BrokerUserRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir usuário do broker",
                $"Excluir o usuário \"{row.UserName}\"? Clientes que usam este usuário não conseguirão mais conectar.", "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.RemoveBrokerUserAsync(row.UserName);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir usuário do broker", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        await LoadSettingsAsync();
    }

    [RelayCommand]
    private async Task DisconnectClientAsync(BrokerClientRow? row)
    {
        if (row is null || !_dialogs.Confirm("Desconectar cliente",
                $"Desconectar o cliente \"{row.ClientId}\" ({row.RemoteAddress})? Ele pode reconectar sozinho, se estiver configurado para isso.",
                "Desconectar", danger: true))
        {
            return;
        }

        var result = await _operations.DisconnectClientAsync(row.ClientId);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Desconectar cliente", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        if (!result.Value.Success)
        {
            _dialogs.ShowError("Desconectar cliente", result.Value.Message);
        }

        _poller.Reset();
    }
}
