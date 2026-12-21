using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CodeControl.Core.Abstractions;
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
    LayoutStore layout)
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
}
