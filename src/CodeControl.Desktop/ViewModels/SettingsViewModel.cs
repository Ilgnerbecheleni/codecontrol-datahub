using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CodeControl.Application.Api;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Api;
using CodeControl.Desktop.Services;
using CodeControl.Infrastructure.Paths;
using CodeControl.Storage.Sqlite;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

public sealed record AccessRow(string Time, string UserName, bool Success, string Result, string Machine);

public sealed record AuditRow(string Time, string UserName, string Action, string Entity);

/// <summary>Tema, diretórios, banco de configurações e históricos de acesso/auditoria.</summary>
public sealed partial class SettingsViewModel(
    ThemeService theme,
    AppPaths paths,
    ConfigDatabase database,
    ConfigDatabaseMigrator migrator,
    IAccessLogRepository accessLog,
    IAuditRepository audit,
    LayoutStore layout,
    RestApiService restApi,
    IRuntimeClient runtime,
    IDialogService dialogs)
    : DocumentViewModel("settings", "Configurações", "\uE713")
{
    public IReadOnlyList<Option<AppTheme>> Themes { get; } = [new(AppTheme.Dark, "Escuro"), new(AppTheme.Light, "Claro")];

    public ObservableCollection<AccessRow> Accesses { get; } = [];

    public ObservableCollection<AuditRow> AuditEntries { get; } = [];

    public string DataDirectory => paths.Root;

    public string ConfigDatabasePath => database.DatabasePath;

    public string LogsDirectory => paths.Logs;

    public string HistoryDirectory => paths.History;

    public string BackupsDirectory => paths.Backups;

    public string LayoutFile => layout.FilePath;

    public string SchemaVersion => $"Versão do schema: {ConfigDatabaseMigrator.LatestVersion}";

    [ObservableProperty]
    private Option<AppTheme>? _selectedTheme;

    [ObservableProperty]
    private string _databaseSize = "—";

    [ObservableProperty]
    private string? _integrityResult;

    [ObservableProperty]
    private bool? _integrityOk;

    // ---------------- API REST (etapa 10) ----------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApiAddress))]
    private bool _apiEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApiAddress))]
    private string _apiPort = RestApiSettings.DefaultPort.ToString(CultureInfo.CurrentCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApiAddress))]
    private bool _apiAllowRemote;

    [ObservableProperty]
    private string _apiTokenInfo = "Nenhum token gerado.";

    /// <summary>Token recém-gerado: mostrado uma única vez (não fica gravado em lugar nenhum).</summary>
    [ObservableProperty]
    private string? _newApiToken;

    [ObservableProperty]
    private string? _apiMessage;

    [ObservableProperty]
    private bool _apiMessageOk;

    public string ApiAddress => $"http://{(ApiAllowRemote ? Environment.MachineName.ToLowerInvariant() : "127.0.0.1")}:{ApiPort}/api/v1";

    public string ApiHostNote => runtime.HostKind == RuntimeHostKind.Service
        ? "A API roda no serviço do Windows: continua atendendo com a interface fechada. Alterações valem em poucos segundos, sem reiniciar."
        : "A API só funciona com o serviço do Windows instalado (nesta execução o motor está integrado à interface).";

    partial void OnSelectedThemeChanged(Option<AppTheme>? value)
    {
        if (value is not null && value.Value != theme.Current)
        {
            theme.Apply(value.Value);
            layout.Current.Theme = value.Value;
        }
    }

    protected override async Task LoadAsync()
    {
        SelectedTheme = Themes.First(t => t.Value == theme.Current);
        await LoadApiAsync();
        await ReloadLogsAsync();
    }

    [RelayCommand]
    private async Task ReloadLogsAsync()
    {
        DatabaseSize = ShellViewModel.FormatBytes(await Task.Run(() => new FileInfo(database.DatabasePath).Length));

        Accesses.Clear();
        foreach (var a in await accessLog.ListRecentAsync(50))
        {
            Accesses.Add(new AccessRow(
                a.Timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.CurrentCulture),
                a.UserName,
                a.Success,
                a.Success ? "Sucesso" : a.Reason ?? "Falha",
                a.Machine ?? string.Empty));
        }

        AuditEntries.Clear();
        foreach (var e in await audit.ListRecentAsync(50))
        {
            AuditEntries.Add(new AuditRow(
                e.Timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.CurrentCulture),
                e.UserName ?? "sistema",
                e.Action,
                string.IsNullOrEmpty(e.Details) ? e.EntityType : $"{e.EntityType}: {e.Details}"));
        }
    }

    [RelayCommand]
    private async Task CheckIntegrityAsync()
    {
        IntegrityResult = "Verificando…";
        IntegrityOk = null;
        var ok = await Task.Run(migrator.CheckIntegrity);
        IntegrityOk = ok;
        IntegrityResult = ok ? "Banco de configurações íntegro (PRAGMA quick_check = ok)." : "Foram encontrados problemas de integridade. Verifique os logs e faça um backup.";
    }

    internal async Task LoadApiAsync()
    {
        var api = await restApi.GetAsync();
        ApiEnabled = api.Enabled;
        ApiPort = api.Port.ToString(CultureInfo.CurrentCulture);
        ApiAllowRemote = api.AllowRemote;
        ShowTokenInfo(api);
    }

    private void ShowTokenInfo(RestApiSettings api) =>
        ApiTokenInfo = api.HasToken
            ? $"Token em uso termina em …{api.TokenHint} (gerado em {api.TokenCreatedAt?.ToLocalTime():dd/MM/yyyy HH:mm})."
            : "Nenhum token gerado. Gere um antes de ligar a API.";

    [RelayCommand]
    private async Task SaveApiAsync()
    {
        if (!int.TryParse(ApiPort, NumberStyles.None, CultureInfo.CurrentCulture, out var port))
        {
            ShowApi(false, "Informe a porta com números (ex.: 8095).");
            return;
        }

        var result = await restApi.SaveAsync(ApiEnabled, port, ApiAllowRemote);
        if (result.IsFailure)
        {
            ShowApi(false, result.ErrorMessage);
            return;
        }

        ShowApi(true, ApiEnabled
            ? $"API ligada em {ApiAddress}.{(ApiAllowRemote ? " Libere a porta no Firewall do Windows para acesso pela rede." : string.Empty)}"
            : "API desligada.");
        await ReloadLogsAsync();
    }

    [RelayCommand]
    private async Task GenerateApiTokenAsync()
    {
        var result = await restApi.GenerateTokenAsync();
        if (result.IsFailure)
        {
            ShowApi(false, result.ErrorMessage);
            return;
        }

        NewApiToken = result.Value;
        ShowTokenInfo(await restApi.GetAsync());
        ShowApi(true, "Token novo gerado. Copie agora: ele não será mostrado de novo. O token anterior deixou de valer.");
        await ReloadLogsAsync();
    }

    [RelayCommand]
    private void CopyApiToken()
    {
        if (NewApiToken is { } token && dialogs.CopyText(token))
        {
            ShowApi(true, "Token copiado. Use no cabeçalho Authorization: Bearer <token>.");
        }
    }

    private void ShowApi(bool ok, string message)
    {
        ApiMessageOk = ok;
        ApiMessage = message;
    }
}
