using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Application.Alarms;
using CodeControl.Application.Mqtt;
using CodeControl.Contracts;
using CodeControl.Core.Alarms;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Alarms;

public sealed class NotificationGroupRow(NotificationGroup g)
{
    public NotificationGroup Group { get; } = g;

    public string Name => Group.Name;

    public string Recipients => string.Join(", ", Group.Recipients);

    public string Count => Group.Recipients.Count.ToString(CultureInfo.CurrentCulture);

    public string Enabled => Group.Enabled ? "Sim" : "Não";
}

public sealed class NotificationRow(NotificationRecord n)
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;

    public string Created => n.CreatedAt.ToLocalTime().ToString("dd/MM HH:mm:ss", C);

    public string Channel => n.Channel;

    public string Recipients => n.Recipients;

    public string Subject => n.Subject;

    public NotificationStatus Status => n.Status;

    public string StatusText => n.Status switch
    {
        NotificationStatus.Sent => $"Enviado {n.SentAt?.ToLocalTime().ToString("HH:mm:ss", C)}",
        NotificationStatus.Failed => "Falhou",
        _ => n.NextAttemptAt is { } next ? $"Aguardando ({next.ToLocalTime():HH:mm:ss})" : "Na fila",
    };

    public string Attempts => n.Attempts.ToString(C);

    public string Error => n.LastError ?? string.Empty;
}

/// <summary>Tela de notificações (seção 23): servidor SMTP, e-mail de teste, grupos de destinatários e envios.</summary>
public sealed partial class NotificationsViewModel : DocumentViewModel
{
    private readonly AlarmConfigurationService _config;
    private readonly AlarmOperationsService _operations;
    private readonly IDialogService _dialogs;
    private readonly Mqtt.Poller _poller = new(TimeSpan.FromSeconds(3));

    public NotificationsViewModel(AlarmConfigurationService config, AlarmOperationsService operations, IDialogService dialogs)
        : base("notifications", "Notificações", "\uE91C")
    {
        _config = config;
        _operations = operations;
        _dialogs = dialogs;
        SelectedSecurity = SecurityOptions[1];
    }

    public ObservableCollection<NotificationGroupRow> Groups { get; } = [];

    public ObservableCollection<NotificationRow> Sends { get; } = [];

    public ObservableCollection<string> Errors { get; } = [];

    public IReadOnlyList<Option<SmtpSecurity>> SecurityOptions { get; } =
    [
        new(SmtpSecurity.Auto, "Automático (STARTTLS se disponível)"),
        new(SmtpSecurity.StartTls, "STARTTLS (porta 587)"),
        new(SmtpSecurity.Tls, "TLS/SSL (porta 465)"),
        new(SmtpSecurity.None, "Sem criptografia (rede interna)"),
    ];

    public bool CanManage => _config.CanEdit;

    [ObservableProperty]
    private bool _smtpEnabled;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private string _port = "587";

    [ObservableProperty]
    private Option<SmtpSecurity>? _selectedSecurity;

    [ObservableProperty]
    private string? _userName;

    public string? Password { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordHint))]
    private bool _hasPassword;

    [ObservableProperty]
    private bool _clearPassword;

    public string PasswordHint => HasPassword ? "Senha guardada protegida (DPAPI). Deixe em branco para manter." : "Guardada protegida (DPAPI); nunca exibida nem registrada em log.";

    [ObservableProperty]
    private string _fromAddress = string.Empty;

    [ObservableProperty]
    private string? _fromName = "CodeControl DataHub";

    [ObservableProperty]
    private string _maxPerHour = "60";

    [ObservableProperty]
    private string _timeoutSeconds = "30";

    [ObservableProperty]
    private string? _testRecipient;

    [ObservableProperty]
    private bool _isTesting;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _messageSuccess = true;

    [ObservableProperty]
    private string _queueText = string.Empty;

    /// <summary>A view limpa a caixa de senha depois de salvar (PasswordBox não tem binding).</summary>
    public event EventHandler? PasswordSaved;

    protected override async Task LoadAsync()
    {
        await LoadSmtpAsync();
        await ReloadGroupsAsync();
        await RefreshSendsAsync();
    }

    public override void Refresh() => _poller.Tick(RefreshSendsAsync, ex => QueueText = "Sem resposta do motor: " + ex.Message);

    private async Task LoadSmtpAsync()
    {
        var s = await _config.GetSmtpAsync();
        var c = CultureInfo.CurrentCulture;
        SmtpEnabled = s.Enabled;
        Host = s.Host;
        Port = s.Port.ToString(c);
        SelectedSecurity = SecurityOptions.First(o => o.Value == s.Security);
        UserName = s.User;
        HasPassword = s.ProtectedPassword is not null;
        ClearPassword = false;
        FromAddress = s.FromAddress;
        FromName = s.FromName;
        MaxPerHour = s.MaxPerHour.ToString(c);
        TimeoutSeconds = s.TimeoutSeconds.ToString(c);
    }

    [RelayCommand]
    public async Task<bool> SaveSmtpAsync()
    {
        var p = new FormParser();
        var smtp = new SmtpSettings
        {
            Enabled = SmtpEnabled,
            Host = Host,
            Port = p.Int(Port, "Porta"),
            Security = SelectedSecurity?.Value ?? SmtpSecurity.StartTls,
            User = UserName,
            FromAddress = FromAddress,
            FromName = FromName,
            MaxPerHour = p.Int(MaxPerHour, "Limite por hora"),
            TimeoutSeconds = p.Int(TimeoutSeconds, "Tempo limite"),
        };
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return false;
        }

        var password = string.IsNullOrWhiteSpace(UserName) || ClearPassword ? SecretUpdate.Clear : string.IsNullOrEmpty(Password) ? SecretUpdate.Keep : SecretUpdate.Set(Password);
        var result = await _config.SaveSmtpAsync(smtp, password);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return false;
        }

        Errors.Clear();
        Password = null;
        PasswordSaved?.Invoke(this, EventArgs.Empty);
        await LoadSmtpAsync();
        Show(true, SmtpEnabled ? "Configurações de e-mail salvas. Use \"Enviar e-mail de teste\" para conferir." : "Configurações salvas. O envio de e-mail está desativado: as notificações ficam na fila.");
        return true;
    }

    [RelayCommand]
    public async Task SendTestAsync()
    {
        if (string.IsNullOrWhiteSpace(TestRecipient))
        {
            Show(false, "Informe o endereço que vai receber o e-mail de teste.");
            return;
        }

        IsTesting = true;
        try
        {
            var result = await _operations.SendTestEmailAsync(TestRecipient);
            Show(result.IsSuccess && result.Value.Success, result.IsSuccess ? result.Value.Message : result.ErrorMessage);
            await RefreshSendsAsync();
        }
        finally
        {
            IsTesting = false;
        }
    }

    public async Task ReloadGroupsAsync()
    {
        Groups.Clear();
        foreach (var g in await _config.ListGroupsAsync())
        {
            Groups.Add(new NotificationGroupRow(g));
        }
    }

    public async Task RefreshSendsAsync()
    {
        var list = await _operations.GetNotificationsAsync(300);
        Sends.Clear();
        foreach (var n in list)
        {
            Sends.Add(new NotificationRow(n));
        }

        var pending = list.Count(n => n.Status == NotificationStatus.Pending);
        var failed = list.Count(n => n.Status == NotificationStatus.Failed);
        QueueText = list.Count == 0 ? "Nenhum envio ainda." : $"{list.Count} envio(s) recente(s) · {pending} na fila · {failed} com falha";
    }

    [RelayCommand]
    private async Task NewGroupAsync()
    {
        if (await _dialogs.EditAsync<NotificationGroupEditorViewModel>(vm =>
            {
                vm.Initialize(null);
                return Task.CompletedTask;
            }, 560, 520) is not null)
        {
            await ReloadGroupsAsync();
        }
    }

    [RelayCommand]
    private async Task EditGroupAsync(NotificationGroupRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<NotificationGroupEditorViewModel>(vm =>
            {
                vm.Initialize(row.Group);
                return Task.CompletedTask;
            }, 560, 520) is not null)
        {
            await ReloadGroupsAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(NotificationGroupRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir grupo", $"Excluir o grupo \"{row.Name}\"?", "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.DeleteGroupAsync(row.Group.Id);
        Show(result.IsSuccess, result.IsSuccess ? $"Grupo \"{row.Name}\" excluído." : result.ErrorMessage);
        await ReloadGroupsAsync();
    }

    [RelayCommand]
    private async Task RetryFailedAsync()
    {
        var result = await _operations.RetryFailedAsync();
        Show(result.IsSuccess, result.IsSuccess ? result.Value.Message : result.ErrorMessage);
        await RefreshSendsAsync();
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    private void Show(bool success, string? message)
    {
        MessageSuccess = success;
        Message = message;
    }
}
