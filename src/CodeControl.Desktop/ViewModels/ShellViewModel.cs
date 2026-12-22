using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using CodeControl.Application.Security;
using CodeControl.Contracts;
using CodeControl.Core.Users;
using CodeControl.Desktop.Converters;
using CodeControl.Desktop.Services;
using CodeControl.Infrastructure.Paths;
using CodeControl.Storage.Sqlite;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeControl.Desktop.ViewModels;

/// <summary>
/// Janela principal: menu lateral, abas, barra de ferramentas de aquisição, barra de status e painel de logs.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, INavigator
{
    private readonly IServiceProvider _services;
    private readonly IRuntimeClient _runtime;
    private readonly IUserSession _session;
    private readonly AuthService _auth;
    private readonly IDialogService _dialogs;
    private readonly LayoutStore _layout;
    private readonly ThemeService _theme;
    private readonly RuntimeTrend _trend;
    private readonly AppPaths _paths;
    private readonly ConfigDatabase _database;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly DispatcherTimer _timer;
    private readonly IMqttRuntime _mqtt;
    private readonly Mqtt.Poller _mqttPoller = new(TimeSpan.FromSeconds(2));
    private readonly Mqtt.Poller _alarmPoller = new(TimeSpan.FromSeconds(2));
    private readonly IAlarmRuntime _alarms;
    private int _tick;
    private bool _measuring;

    public ShellViewModel(
        IServiceProvider services,
        IRuntimeClient runtime,
        IUserSession session,
        AuthService auth,
        IDialogService dialogs,
        LayoutStore layout,
        ThemeService theme,
        RuntimeTrend trend,
        AppPaths paths,
        ConfigDatabase database,
        LogPanelViewModel logs,
        IMqttRuntime mqtt,
        IAlarmRuntime alarms,
        ILogger<ShellViewModel> logger)
    {
        _mqtt = mqtt;
        _alarms = alarms;
        _services = services;
        _runtime = runtime;
        _session = session;
        _auth = auth;
        _dialogs = dialogs;
        _layout = layout;
        _theme = theme;
        _trend = trend;
        _paths = paths;
        _database = database;
        _logger = logger;
        Logs = logs;

        NavigationItems = NavigationCatalog.Items;
        _runtime.StateChanged += (_, _) => System.Windows.Application.Current.Dispatcher.InvokeAsync(OnAcquisitionStateChanged);

        var settings = layout.Current;
        _isSidebarCollapsed = settings.SidebarCollapsed;
        // O painel de logs começa sempre fechado (pedido do usuário): abre pelo menu, pela barra de status ou Ctrl+L.
        _isLogPanelVisible = false;
        _logPanelHeight = Math.Clamp(settings.LogPanelHeight, 90, 600);

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => OnTick();
        OnAcquisitionStateChanged();
    }

    public event EventHandler? LogoutRequested;

    /// <summary>Resumo do broker interno na barra de status ("off", "running" ou "error" define a cor).</summary>
    [ObservableProperty]
    private string _mqttStatusText = "MQTT: consultando…";

    [ObservableProperty]
    private string _mqttStatusKind = "off";

    /// <summary>Resumo dos alarmes na barra de status: "none", "active" (todos reconhecidos), "unacked" ou "critical".</summary>
    [ObservableProperty]
    private string _alarmStatusText = "Alarmes: consultando…";

    [ObservableProperty]
    private string _alarmStatusKind = "none";

    private async Task RefreshAlarmStatusAsync()
    {
        var s = await _alarms.GetSummaryAsync();
        AlarmStatusKind = s.Unacknowledged > 0
            ? s.HighestUnacknowledged >= Core.Alarms.AlarmPriority.High ? "critical" : "unacked"
            : s.Active > 0 ? "active" : "none";
        AlarmStatusText = s.Active == 0 && s.Unacknowledged == 0
            ? "Alarmes: nenhum ativo"
            : s.Unacknowledged > 0 ? $"Alarmes: {s.Active} ativo(s) · {s.Unacknowledged} sem reconhecimento" : $"Alarmes: {s.Active} ativo(s)";
        if (s.FailedNotifications > 0)
        {
            AlarmStatusText += $" · {s.FailedNotifications} e-mail(s) com falha";
        }
    }

    [RelayCommand]
    private void OpenAlarms() => Open("alarms");

    private async Task RefreshMqttStatusAsync()
    {
        var status = await _mqtt.GetBrokerStatusAsync();
        (MqttStatusKind, MqttStatusText) = status switch
        {
            { Running: true } => ("running", $"MQTT: {status.ListenAddress}:{status.Port} · {status.ConnectedClients} cliente(s)"),
            { Enabled: false } => ("off", "MQTT: broker desligado"),
            _ => ("error", "MQTT: broker parado (veja Broker MQTT)"),
        };
    }

    public IReadOnlyList<NavigationItem> NavigationItems { get; }

    public ObservableCollection<DocumentViewModel> Documents { get; } = [];

    public LogPanelViewModel Logs { get; }

    public string ProductName => AppInfo.ProductName;

    public string Version => $"v{AppInfo.Version}";

    public string ProjectName => "Projeto local";

    public string UserDisplayName => _session.Current?.FullName ?? string.Empty;

    public string UserRoleText => _session.Current?.ProfileName ?? string.Empty;

    public string UserInitials => string.Concat((_session.Current?.FullName ?? "?")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));

    public bool IsDarkTheme => _theme.Current == AppTheme.Dark;

    [ObservableProperty]
    private DocumentViewModel? _selectedDocument;

    [ObservableProperty]
    private NavigationItem? _selectedNavigation;

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isLogPanelVisible;

    [ObservableProperty]
    private double _logPanelHeight;

    [ObservableProperty]
    private AcquisitionState _acquisitionState;

    [ObservableProperty]
    private string _acquisitionText = string.Empty;

    [ObservableProperty]
    private string _devicesText = "0/0";

    [ObservableProperty]
    private int _variableCount;

    [ObservableProperty]
    private string _readsPerSecondText = "0";

    [ObservableProperty]
    private string _databaseText = "SQLite";

    [ObservableProperty]
    private bool _databaseOk = true;

    [ObservableProperty]
    private string _storageText = "—";

    [ObservableProperty]
    private string _clockText = string.Empty;

    public string RuntimeHostText => _runtime.HostDescription;

    /// <summary>Falso quando a interface perdeu a conexão com o serviço (o motor pode continuar rodando lá).</summary>
    [ObservableProperty]
    private bool _runtimeConnected = true;

    public void Start()
    {
        foreach (var key in _layout.Current.OpenDocuments.Distinct())
        {
            Open(key, select: false);
        }

        if (Documents.Count == 0)
        {
            Open("overview", select: false);
        }

        SelectedDocument = Documents.FirstOrDefault(d => d.Key == _layout.Current.SelectedDocument) ?? Documents[0];
        OnTick();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    public void Open(string key) => Open(key, select: true);

    private void Open(string key, bool select)
    {
        if (key == NavigationCatalog.LogsKey)
        {
            IsLogPanelVisible = true;

            // O item do menu não vira aba: devolve a seleção para a aba atual depois do clique.
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                SelectedNavigation = SelectedDocument is null ? null : NavigationCatalog.Find(SelectedDocument.Key));
            return;
        }

        var existing = Documents.FirstOrDefault(d => d.Key == key);
        if (existing is null)
        {
            existing = CreateDocument(key);
            if (existing is null)
            {
                return;
            }

            Documents.Add(existing);
        }

        if (select)
        {
            SelectedDocument = existing;
        }
    }

    private DocumentViewModel? CreateDocument(string key) => key switch
    {
        "overview" => _services.GetRequiredService<DashboardViewModel>(),
        "devices" => _services.GetRequiredService<DevicesViewModel>(),
        "variables" => _services.GetRequiredService<VariablesViewModel>(),
        "monitoring" => _services.GetRequiredService<MonitoringViewModel>(),
        "diagnostics" => _services.GetRequiredService<DiagnosticsViewModel>(),
        "settings" => _services.GetRequiredService<SettingsViewModel>(),
        "communication" => _services.GetRequiredService<Mqtt.CommunicationViewModel>(),
        "mqtt" => _services.GetRequiredService<Mqtt.MqttBrokerViewModel>(),
        "mqtt-explorer" => _services.GetRequiredService<Mqtt.MqttExplorerViewModel>(),
        "database" => _services.GetRequiredService<Storage.DatabaseViewModel>(),
        "history" => _services.GetRequiredService<History.HistoryViewModel>(),
        "dashboards" => _services.GetRequiredService<Dashboards.DashboardsViewModel>(),
        "users" => _services.GetRequiredService<Users.UsersViewModel>(),
        "reports" => _services.GetRequiredService<Reports.ReportsViewModel>(),
        "licensing" => _services.GetRequiredService<Licensing.LicensingViewModel>(),
        "alarms" => _services.GetRequiredService<Alarms.AlarmsViewModel>(),
        "notifications" => _services.GetRequiredService<Alarms.NotificationsViewModel>(),
        _ => NavigationCatalog.Find(key) is { } item ? new PlaceholderViewModel(item) : null,
    };

    partial void OnSelectedDocumentChanged(DocumentViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        SelectedNavigation = NavigationCatalog.Find(value.Key);
        _ = LoadDocumentAsync(value);
    }

    partial void OnSelectedNavigationChanged(NavigationItem? value)
    {
        if (value is not null && SelectedDocument?.Key != value.Key)
        {
            Open(value.Key);
        }
    }

    private async Task LoadDocumentAsync(DocumentViewModel document)
    {
        try
        {
            await document.EnsureLoadedAsync();
            document.Refresh();
        }
        catch (Exception ex)
        {
            LogDocumentFailed(_logger, ex, document.Title);
            _dialogs.ShowError("Erro ao abrir tela", $"Não foi possível carregar \"{document.Title}\".\n\n{ex.Message}");
        }
    }

    [RelayCommand]
    private void CloseDocument(DocumentViewModel? document)
    {
        if (document is null || !document.CanClose)
        {
            return;
        }

        var index = Documents.IndexOf(document);
        document.Close();
        Documents.Remove(document);
        if (SelectedDocument is null || SelectedDocument == document)
        {
            SelectedDocument = Documents.Count == 0 ? null : Documents[Math.Clamp(index - 1, 0, Documents.Count - 1)];
        }
    }

    [RelayCommand]
    private void CloseOtherDocuments(DocumentViewModel? keep)
    {
        foreach (var doc in Documents.Where(d => d != keep).ToList())
        {
            CloseDocument(doc);
        }
    }

    [RelayCommand]
    private void CloseAllDocuments()
    {
        foreach (var doc in Documents.ToList())
        {
            CloseDocument(doc);
        }
    }

    [RelayCommand]
    private void Navigate(string key) => Open(key);

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    [RelayCommand]
    private void ToggleLogPanel() => IsLogPanelVisible = !IsLogPanelVisible;

    [RelayCommand]
    private void ToggleTheme()
    {
        _theme.Apply(_theme.Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark);
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    private bool CanControl() =>
        _session.Current?.Has(Permission.ControlAcquisition) == true;

    private bool CanStart() => CanControl() && AcquisitionState is AcquisitionState.Stopped or AcquisitionState.Paused;

    private bool CanPause() => CanControl() && AcquisitionState == AcquisitionState.Running;

    private bool CanStopAcquisition() => CanControl() && AcquisitionState is AcquisitionState.Running or AcquisitionState.Paused;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAcquisitionAsync() => RunRuntimeCommandAsync("iniciar", _runtime.StartAsync);

    [RelayCommand(CanExecute = nameof(CanPause))]
    private Task PauseAcquisitionAsync() => RunRuntimeCommandAsync("pausar", _runtime.PauseAsync);

    [RelayCommand(CanExecute = nameof(CanStopAcquisition))]
    private Task StopAcquisitionAsync() => RunRuntimeCommandAsync("parar", _runtime.StopAsync);

    private async Task RunRuntimeCommandAsync(string action, Func<CancellationToken, Task> command)
    {
        try
        {
            await Task.Run(() => command(CancellationToken.None));
        }
        catch (Exception ex)
        {
            LogRuntimeCommandFailed(_logger, ex, action);
            _dialogs.ShowError("Aquisição", $"Não foi possível {action} a aquisição.\n\n{ex.Message}");
        }
    }

    /// <summary>Salva o layout (abas abertas, painéis, tema, janela). Os cadastros já são gravados ao confirmar cada edição.</summary>
    [RelayCommand]
    private void SaveWorkspace()
    {
        try
        {
            CaptureLayout();
            _layout.Save();
            LogWorkspaceSaved(_logger, _layout.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowError("Salvar", $"Não foi possível salvar o layout.\n\n{ex.Message}");
        }
    }

    public void CaptureLayout()
    {
        var settings = _layout.Current;
        settings.SidebarCollapsed = IsSidebarCollapsed;
        settings.LogPanelHeight = LogPanelHeight;
        settings.Theme = _theme.Current;
        settings.OpenDocuments = [.. Documents.Select(d => d.Key)];
        settings.SelectedDocument = SelectedDocument?.Key;
    }

    [RelayCommand]
    private void LockSession() => _services.GetRequiredService<Services.SessionLockService>().Lock();

    [RelayCommand]
    private async Task ChangePasswordAsync()
    {
        if (await _dialogs.EditAsync<Users.PasswordEditorViewModel>(vm =>
            {
                vm.Initialize(null);
                return Task.CompletedTask;
            }, 520, 480) is not null)
        {
            _dialogs.ShowInfo("Senha alterada", "Sua senha foi alterada. Use a nova senha no próximo login.");
        }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        if (AcquisitionState != AcquisitionState.Stopped &&
            !_dialogs.Confirm("Encerrar sessão", "A aquisição continua ativa enquanto o aplicativo estiver aberto. Deseja encerrar a sessão?", "Encerrar sessão"))
        {
            return;
        }

        await _auth.LogoutAsync();
        LogoutRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenFolder(_paths.Root);

    [RelayCommand]
    private void OpenLogsFolder() => OpenFolder(_paths.Logs);

    [RelayCommand]
    private void ShowAbout() => _dialogs.ShowInfo(
        "Sobre",
        $"{AppInfo.ProductName} {Version}\nFabricante: {AppInfo.Manufacturer}\nIndustrial Data Acquisition & IoT Gateway\n\n" +
        $".NET {Environment.Version} · {(Environment.Is64BitProcess ? "64 bits" : "32 bits")}\nDados: {_paths.Root}");

    [RelayCommand]
    private async Task NewDeviceAsync()
    {
        var device = await _dialogs.EditDeviceAsync(null);
        if (device is not null)
        {
            Open("devices");
        }
    }

    [RelayCommand]
    private async Task NewVariableAsync()
    {
        var variable = await _dialogs.EditVariableAsync(null, null);
        if (variable is not null)
        {
            Open("variables");
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _dialogs.ShowError("Abrir pasta", $"Não foi possível abrir {path}.\n\n{ex.Message}");
        }
    }

    private void OnAcquisitionStateChanged()
    {
        AcquisitionState = _runtime.State;
        AcquisitionText = DisplayText.For(AcquisitionState);
        StartAcquisitionCommand.NotifyCanExecuteChanged();
        PauseAcquisitionCommand.NotifyCanExecuteChanged();
        StopAcquisitionCommand.NotifyCanExecuteChanged();
    }

    private void OnTick()
    {
        _tick++;
        ClockText = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.CurrentCulture);
        RuntimeConnected = _runtime.GetConnectionInfo().IsConnected;
        OnPropertyChanged(nameof(RuntimeHostText));
        if (AcquisitionState != _runtime.State)
        {
            OnAcquisitionStateChanged();
        }
        Logs.Flush();

        var statuses = _runtime.GetDeviceStatuses();
        var enabled = statuses.Count(s => s.State != DeviceConnectionState.Disabled);
        DevicesText = $"{statuses.Count(s => s.State == DeviceConnectionState.Connected)}/{enabled}";
        VariableCount = _runtime.GetVariableSnapshots().Count;

        if (_tick % 2 == 0)
        {
            var stats = _runtime.GetStatistics();
            ReadsPerSecondText = stats.ReadsPerSecond.ToString("N0", CultureInfo.CurrentCulture);
            _trend.Sample(stats);
        }

        _alarmPoller.Tick(RefreshAlarmStatusAsync, _ =>
        {
            AlarmStatusKind = "none";
            AlarmStatusText = "Alarmes: sem resposta do motor";
        });
        _mqttPoller.Tick(RefreshMqttStatusAsync, ex =>
        {
            MqttStatusKind = "error";
            MqttStatusText = "MQTT: sem resposta do motor";
        });

        try
        {
            SelectedDocument?.Refresh();
        }
        catch (Exception ex)
        {
            // Uma tela com erro de atualização não derruba o timer; o erro vai para o log (não é ocultado).
            LogRefreshFailed(_logger, ex, SelectedDocument?.Title ?? "?");
        }

        if (_tick % 20 == 1 && !_measuring)
        {
            _ = MeasureStorageAsync();
        }
    }

    private async Task MeasureStorageAsync()
    {
        _measuring = true;
        try
        {
            var (used, dbSize, ok) = await Task.Run(() =>
            {
                var size = new FileInfo(_database.DatabasePath).Length;
                return (_paths.MeasureUsedBytes(), size, File.Exists(_database.DatabasePath));
            });
            StorageText = FormatBytes(used);
            DatabaseOk = ok;
            DatabaseText = ok ? $"SQLite · {FormatBytes(dbSize)}" : "SQLite indisponível";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DatabaseOk = false;
            DatabaseText = "SQLite indisponível";
            LogStorageFailed(_logger, ex);
        }
        finally
        {
            _measuring = false;
        }
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:N1} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:N2} GB",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Área de trabalho salva em {Path}.")]
    private static partial void LogWorkspaceSaved(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao abrir a tela {Title}.")]
    private static partial void LogDocumentFailed(ILogger logger, Exception ex, string title);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao {Action} a aquisição.")]
    private static partial void LogRuntimeCommandFailed(ILogger logger, Exception ex, string action);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Falha ao atualizar a tela {Title}.")]
    private static partial void LogRefreshFailed(ILogger logger, Exception ex, string title);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Falha ao medir o armazenamento.")]
    private static partial void LogStorageFailed(ILogger logger, Exception ex);
}
