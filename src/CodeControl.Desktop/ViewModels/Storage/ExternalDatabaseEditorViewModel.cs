using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Storage;
using CodeControl.Core.Storage;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Storage;

/// <summary>Cadastro de um banco externo (SQL Server, MySQL, MariaDB ou PostgreSQL) e do seu buffer offline.</summary>
public sealed partial class ExternalDatabaseEditorViewModel(StorageConfigurationService config) : ObservableObject, IEditorDialog
{
    private ExternalDatabase? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE1D3";

    public string SaveText => "Salvar banco";

    public ExternalDatabase? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public IReadOnlyList<Option<ExternalDatabaseKind>> Kinds { get; } =
        [.. Enum.GetValues<ExternalDatabaseKind>().Select(k => new Option<ExternalDatabaseKind>(k, k.DisplayName()))];

    public IReadOnlyList<Option<BufferFullPolicy>> BufferPolicies { get; } =
    [
        new(BufferFullPolicy.DiscardOldest, "Descartar os mais antigos (com registro em log)"),
        new(BufferFullPolicy.RejectNew, "Recusar os novos (com registro em log)"),
    ];

    [ObservableProperty]
    private string _windowTitle = "Novo banco externo";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SupportsIntegratedSecurity), nameof(SupportsSchema), nameof(SchemaHint), nameof(IsSqlServer))]
    private Option<ExternalDatabaseKind>? _selectedKind;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private string _port = "5432";

    [ObservableProperty]
    private string _database = string.Empty;

    [ObservableProperty]
    private string? _schema;

    [ObservableProperty]
    private string? _userName;

    public string? Password { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordHint))]
    private bool _hasPassword;

    [ObservableProperty]
    private bool _clearPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesCredentials))]
    private bool _integratedSecurity;

    [ObservableProperty]
    private bool _useTls;

    [ObservableProperty]
    private bool _trustServerCertificate;

    [ObservableProperty]
    private string _timeoutSeconds = "15";

    [ObservableProperty]
    private string _writeIntervalMs = "5000";

    [ObservableProperty]
    private string _batchSize = "500";

    [ObservableProperty]
    private bool _autoReconnect = true;

    [ObservableProperty]
    private string _variablesTable = "Variables";

    [ObservableProperty]
    private string _historyTable = "History";

    [ObservableProperty]
    private string _bufferMaxRecords = "1000000";

    [ObservableProperty]
    private string _bufferRetentionHours = "168";

    [ObservableProperty]
    private string _recoveryRecordsPerSecond = "2000";

    [ObservableProperty]
    private Option<BufferFullPolicy>? _selectedBufferPolicy;

    [ObservableProperty]
    private string _capacityAlertPercent = "80";

    [ObservableProperty]
    private bool _enabled;

    public bool IsSqlServer => SelectedKind?.Value == ExternalDatabaseKind.SqlServer;

    public bool SupportsIntegratedSecurity => SelectedKind?.Value.SupportsIntegratedSecurity() ?? false;

    public bool UsesCredentials => !(SupportsIntegratedSecurity && IntegratedSecurity);

    public bool SupportsSchema => SelectedKind?.Value is ExternalDatabaseKind.SqlServer or ExternalDatabaseKind.PostgreSql;

    public string SchemaHint => SelectedKind?.Value.DefaultSchema() is { } s ? $"Em branco: {s}." : "MySQL/MariaDB não usam schema: as tabelas ficam no banco informado.";

    public string PasswordHint => HasPassword ? "Senha guardada protegida. Deixe em branco para manter." : "Guardada protegida (DPAPI) e nunca exibida nem registrada em log.";

    partial void OnSelectedKindChanged(Option<ExternalDatabaseKind>? oldValue, Option<ExternalDatabaseKind>? newValue)
    {
        // Troca a porta só se ela ainda era a padrão do tipo anterior: não apaga uma porta digitada.
        if (newValue is not null && (oldValue is null || Port == oldValue.Value.DefaultPort().ToString(CultureInfo.CurrentCulture)))
        {
            Port = newValue.Value.DefaultPort().ToString(CultureInfo.CurrentCulture);
        }

        OnPropertyChanged(nameof(UsesCredentials));
    }

    public Task InitializeAsync(ExternalDatabase? database)
    {
        SelectedKind = Kinds.First(k => k.Value == ExternalDatabaseKind.PostgreSql);
        SelectedBufferPolicy = BufferPolicies[0];
        _original = database;
        if (database is null)
        {
            return Task.CompletedTask;
        }

        var c = CultureInfo.CurrentCulture;
        WindowTitle = $"Editar banco externo — {database.Name}";
        Name = database.Name;
        SelectedKind = Kinds.First(k => k.Value == database.Kind);
        Host = database.Host;
        Port = database.Port.ToString(c);
        Database = database.Database;
        Schema = database.Schema;
        UserName = database.UserName;
        HasPassword = database.ProtectedPassword is not null;
        IntegratedSecurity = database.IntegratedSecurity;
        UseTls = database.UseTls;
        TrustServerCertificate = database.TrustServerCertificate;
        TimeoutSeconds = database.TimeoutSeconds.ToString(c);
        WriteIntervalMs = database.WriteIntervalMs.ToString(c);
        BatchSize = database.BatchSize.ToString(c);
        AutoReconnect = database.AutoReconnect;
        VariablesTable = database.VariablesTable;
        HistoryTable = database.HistoryTable;
        BufferMaxRecords = database.BufferMaxRecords.ToString(c);
        BufferRetentionHours = database.BufferRetentionHours.ToString(c);
        RecoveryRecordsPerSecond = database.RecoveryRecordsPerSecond.ToString(c);
        SelectedBufferPolicy = BufferPolicies.First(b => b.Value == database.BufferFullPolicy);
        CapacityAlertPercent = database.CapacityAlertPercent.ToString(c);
        Enabled = database.Enabled;
        return Task.CompletedTask;
    }

    /// <summary>Resultado do último "Testar conexão" (null = ainda não testado ou testando).</summary>
    [ObservableProperty]
    private bool? _testSucceeded;

    [ObservableProperty]
    private string _testMessage = "Confere servidor, porta, banco, usuário e senha antes de salvar. Nada é gravado.";

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        var (database, errors) = BuildDatabase();
        if (errors.Count > 0)
        {
            TestSucceeded = false;
            TestMessage = string.Join(" ", errors);
            return;
        }

        TestSucceeded = null;
        TestMessage = $"Conectando a {database.Endpoint}…";
        var result = await config.TestDatabaseSettingsAsync(database, PasswordUpdate());
        TestSucceeded = result.IsSuccess;
        TestMessage = result.IsSuccess ? result.Value : result.ErrorMessage;
    }

    private SecretUpdate PasswordUpdate() =>
        !UsesCredentials || ClearPassword ? SecretUpdate.Clear : string.IsNullOrEmpty(Password) ? SecretUpdate.Keep : SecretUpdate.Set(Password);

    [RelayCommand]
    private async Task SaveAsync()
    {
        var (database, errors) = BuildDatabase();
        if (errors.Count > 0)
        {
            ErrorList.Show(Errors, errors);
            return;
        }

        var result = await config.SaveDatabaseAsync(database, PasswordUpdate());
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        Saved = result.Value;
        CloseRequested?.Invoke(this, true);
    }

    private (ExternalDatabase Database, List<string> Errors) BuildDatabase()
    {
        var p = new FormParser();
        long bufferMax = 0;
        if (!long.TryParse(BufferMaxRecords?.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out bufferMax))
        {
            p.Errors.Add("Capacidade do buffer: informe um número inteiro.");
        }

        var database = new ExternalDatabase
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            Kind = SelectedKind?.Value ?? ExternalDatabaseKind.PostgreSql,
            Host = Host,
            Port = p.Int(Port, "Porta"),
            Database = Database,
            Schema = SupportsSchema && !string.IsNullOrWhiteSpace(Schema) ? Schema.Trim() : null,
            UserName = UsesCredentials && !string.IsNullOrWhiteSpace(UserName) ? UserName.Trim() : null,
            IntegratedSecurity = SupportsIntegratedSecurity && IntegratedSecurity,
            UseTls = UseTls,
            TrustServerCertificate = TrustServerCertificate,
            TimeoutSeconds = p.Int(TimeoutSeconds, "Tempo limite"),
            WriteIntervalMs = p.Int(WriteIntervalMs, "Intervalo de envio"),
            BatchSize = p.Int(BatchSize, "Tamanho do lote"),
            AutoReconnect = AutoReconnect,
            VariablesTable = VariablesTable?.Trim() ?? string.Empty,
            HistoryTable = HistoryTable?.Trim() ?? string.Empty,
            BufferMaxRecords = bufferMax,
            BufferRetentionHours = p.Int(BufferRetentionHours, "Retenção do buffer"),
            RecoveryRecordsPerSecond = p.Int(RecoveryRecordsPerSecond, "Velocidade de recuperação"),
            BufferFullPolicy = SelectedBufferPolicy?.Value ?? BufferFullPolicy.DiscardOldest,
            CapacityAlertPercent = p.Int(CapacityAlertPercent, "Alerta de capacidade"),
            Enabled = Enabled,
        };
        return (database, p.Errors);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
