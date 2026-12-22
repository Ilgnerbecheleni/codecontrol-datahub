using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CodeControl.Application.Mqtt;
using CodeControl.Core.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

/// <summary>
/// Cadastro de broker externo (seção 12). Senhas: o campo vazio mantém a atual; nada é lido de volta para a tela.
/// </summary>
public sealed partial class MqttConnectionEditorViewModel(MqttConfigurationService config) : ObservableObject, IEditorDialog
{
    private MqttConnection? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE839";

    public string SaveText => "Salvar conexão";

    public MqttConnection? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public IReadOnlyList<Option<MqttProtocolVersion>> Versions { get; } =
        [new(MqttProtocolVersion.V500, "MQTT 5.0"), new(MqttProtocolVersion.V311, "MQTT 3.1.1")];

    public IReadOnlyList<Option<int>> QosOptions { get; } = QosChoices.All;

    [ObservableProperty]
    private string _windowTitle = "Nova conexão MQTT";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private string _port = "1883";

    [ObservableProperty]
    private string? _clientId;

    [ObservableProperty]
    private string? _userName;

    public string? Password { get; set; }

    [ObservableProperty]
    private bool _hasPassword;

    [ObservableProperty]
    private bool _clearPassword;

    [ObservableProperty]
    private bool _useTls;

    [ObservableProperty]
    private string? _caCertificatePath;

    [ObservableProperty]
    private string? _clientCertificatePath;

    public string? ClientCertificatePassword { get; set; }

    [ObservableProperty]
    private bool _hasClientCertificatePassword;

    [ObservableProperty]
    private bool _allowUntrustedCertificate;

    [ObservableProperty]
    private string _keepAliveSeconds = "30";

    [ObservableProperty]
    private bool _cleanSession = true;

    [ObservableProperty]
    private Option<int>? _selectedQos;

    [ObservableProperty]
    private bool _autoReconnect = true;

    [ObservableProperty]
    private Option<MqttProtocolVersion>? _selectedVersion;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string? _auditInfo;

    public string PasswordHint => HasPassword ? "Senha guardada protegida. Deixe em branco para manter." : "Opcional. Guardada protegida (DPAPI) e nunca exibida.";

    partial void OnUseTlsChanged(bool value)
    {
        if (value && Port == "1883")
        {
            Port = "8883";
        }
        else if (!value && Port == "8883")
        {
            Port = "1883";
        }
    }

    partial void OnHasPasswordChanged(bool value) => OnPropertyChanged(nameof(PasswordHint));

    public Task InitializeAsync(MqttConnection? connection)
    {
        SelectedVersion = Versions[0];
        SelectedQos = QosOptions[1];
        _original = connection;
        if (connection is null)
        {
            return Task.CompletedTask;
        }

        WindowTitle = $"Editar conexão MQTT — {connection.Name}";
        Name = connection.Name;
        Host = connection.Host;
        Port = connection.Port.ToString(CultureInfo.CurrentCulture);
        ClientId = connection.ClientId;
        UserName = connection.UserName;
        HasPassword = connection.ProtectedPassword is not null;
        UseTls = connection.UseTls;
        Port = connection.Port.ToString(CultureInfo.CurrentCulture);
        CaCertificatePath = connection.CaCertificatePath;
        ClientCertificatePath = connection.ClientCertificatePath;
        HasClientCertificatePassword = connection.ProtectedClientCertificatePassword is not null;
        AllowUntrustedCertificate = connection.AllowUntrustedCertificate;
        KeepAliveSeconds = connection.KeepAliveSeconds.ToString(CultureInfo.CurrentCulture);
        CleanSession = connection.CleanSession;
        SelectedQos = QosOptions.First(q => q.Value == connection.Qos);
        AutoReconnect = connection.AutoReconnect;
        SelectedVersion = Versions.First(v => v.Value == connection.ProtocolVersion);
        Enabled = connection.Enabled;
        AuditInfo = $"Criada em {connection.CreatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · Alterada em {connection.UpdatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · ID {connection.Id}";
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var p = new FormParser();
        var connection = new MqttConnection
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            Host = Host,
            Port = p.Int(Port, "Porta"),
            ClientId = ClientId,
            UserName = UserName,
            UseTls = UseTls,
            CaCertificatePath = UseTls ? CaCertificatePath : null,
            ClientCertificatePath = UseTls ? ClientCertificatePath : null,
            AllowUntrustedCertificate = UseTls && AllowUntrustedCertificate,
            KeepAliveSeconds = p.Int(KeepAliveSeconds, "Keep alive"),
            CleanSession = CleanSession,
            Qos = SelectedQos?.Value ?? 1,
            AutoReconnect = AutoReconnect,
            ProtocolVersion = SelectedVersion?.Value ?? MqttProtocolVersion.V500,
            Enabled = Enabled,
        };
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        var password = ClearPassword ? SecretUpdate.Clear : string.IsNullOrEmpty(Password) ? SecretUpdate.Keep : SecretUpdate.Set(Password);
        var certPassword = string.IsNullOrEmpty(ClientCertificatePassword) ? SecretUpdate.Keep : SecretUpdate.Set(ClientCertificatePassword);
        var result = await config.SaveConnectionAsync(connection, password, certPassword);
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

internal static class QosChoices
{
    public static IReadOnlyList<Option<int>> All { get; } =
    [
        new(0, "0 — no máximo uma vez"),
        new(1, "1 — pelo menos uma vez (recomendado)"),
        new(2, "2 — exatamente uma vez"),
    ];
}
