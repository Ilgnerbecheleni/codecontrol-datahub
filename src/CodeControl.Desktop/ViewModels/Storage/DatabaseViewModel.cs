using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Application.Configuration;
using CodeControl.Application.Security;
using CodeControl.Application.Storage;
using CodeControl.Contracts;
using CodeControl.Core.Storage;
using CodeControl.Core.Users;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Storage;

public sealed record ExternalDatabaseRow(
    Guid Id, string Name, string Kind, string Endpoint, bool Enabled, bool Available, string StateText, string Buffer,
    string Sent, string LastSync, string LastError, ExternalDatabase Database);

public sealed record StorageTableRow(
    Guid Id, string Name, string TableName, string Destination, string Mode, string Columns, bool Enabled, string StateText,
    string RowsWritten, string LastRow, string LastError, StorageTable Table);

public sealed record AlertRow(string Time, string Severity, string Message)
{
    public bool IsCritical => Severity is "Crítico" or "Erro";
}

/// <summary>
/// Banco de dados (seções 15 a 19): histórico local, limites globais, bancos externos com buffer offline e tabelas
/// personalizadas. O estado vem do motor (que grava); o cadastro, do banco de configurações.
/// </summary>
public sealed partial class DatabaseViewModel : DocumentViewModel, IDisposable
{
    private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;

    private readonly IStorageRuntime _storage;
    private readonly StorageConfigurationService _config;
    private readonly IUserSession _session;
    private readonly IDialogService _dialogs;
    private readonly CatalogRefresh _refresh;
    private readonly Poller _poller = new(TimeSpan.FromSeconds(2));
    private IReadOnlyList<ExternalDatabase> _databases = [];
    private IReadOnlyList<StorageTable> _tables = [];
    private StorageStatus? _status;

    public DatabaseViewModel(IStorageRuntime storage, StorageConfigurationService config, IUserSession session, IDialogService dialogs, IConfigurationChangeNotifier notifier)
        : base("database", "Banco de dados", "\uE1D3")
    {
        _storage = storage;
        _config = config;
        _session = session;
        _dialogs = dialogs;
        _refresh = new CatalogRefresh(notifier, ReloadAsync);
    }

    public ObservableCollection<ExternalDatabaseRow> Databases { get; } = [];

    public ObservableCollection<StorageTableRow> Tables { get; } = [];

    public ObservableCollection<AlertRow> Alerts { get; } = [];

    public IReadOnlyList<Option<StorageLimitAction>> LimitActions { get; } =
    [
        new(StorageLimitAction.DeleteOldest, "Excluir os registros mais antigos"),
        new(StorageLimitAction.ArchiveThenDelete, "Arquivar (copiar e conferir) e depois excluir"),
        new(StorageLimitAction.StopAndAlert, "Parar de gravar e alertar"),
    ];

    // ---------- Seções da página ----------

    [ObservableProperty]
    private bool _showLocal = true;

    [ObservableProperty]
    private bool _showExternal;

    [ObservableProperty]
    private bool _showTables;

    // ---------- Histórico local ----------

    [ObservableProperty]
    private string _records = "—";

    [ObservableProperty]
    private string _fileSize = "—";

    [ObservableProperty]
    private string _freeDisk = "—";

    [ObservableProperty]
    private string _writeRate = "—";

    [ObservableProperty]
    private string _period = "—";

    [ObservableProperty]
    private string _databasePath = string.Empty;

    [ObservableProperty]
    private string _fileDetail = string.Empty;

    [ObservableProperty]
    private string _maintenance = string.Empty;

    [ObservableProperty]
    private string _counters = string.Empty;

    [ObservableProperty]
    private string? _blockedReason;

    [ObservableProperty]
    private string? _lastError;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private string? _statusError;

    [ObservableProperty]
    private string? _operationResult;

    [ObservableProperty]
    private bool? _operationSuccess;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    public bool IsIdle => !IsBusy;

    // ---------- Limites globais ----------

    [ObservableProperty]
    private string _maxSizeMb = "5120";

    [ObservableProperty]
    private string _maxRecords = "0";

    [ObservableProperty]
    private string _retentionDays = "90";

    [ObservableProperty]
    private string _minFreeDiskMb = "2048";

    [ObservableProperty]
    private Option<StorageLimitAction>? _selectedLimitAction;

    [ObservableProperty]
    private bool _notifyAdministrator = true;

    [ObservableProperty]
    private string? _storageDirectory;

    [ObservableProperty]
    private string? _compactionHour = "3";

    [ObservableProperty]
    private string _compactionMinFreePercent = "20";

    [ObservableProperty]
    private string _cleanupBatchSize = "5000";

    public ObservableCollection<string> LimitErrors { get; } = [];

    [ObservableProperty]
    private string? _limitsSaved;

    public bool HasNoDatabases => Databases.Count == 0;

    public bool HasNoTables => Tables.Count == 0;

    public bool HasNoAlerts => Alerts.Count == 0;

    protected override async Task LoadAsync()
    {
        await LoadLimitsAsync();
        await ReloadAsync();
    }

    public override void Refresh() => _poller.Tick(PollAsync, ex => StatusError = $"Falha ao consultar o motor: {ex.Message}");

    public override void Close() => Dispose();

    public void Dispose() => _refresh.Dispose();

    /// <summary>Mostra uma seção (usado pelos botões de seção e pelo teste de fumaça).</summary>
    public void ShowSection(string section)
    {
        ShowLocal = section == "local";
        ShowExternal = section == "external";
        ShowTables = section == "tables";
    }

    private async Task ReloadAsync()
    {
        _databases = await _config.ListDatabasesAsync();
        _tables = await _config.ListTablesAsync();
        Rebuild();
        _poller.Reset();
    }

    private async Task PollAsync()
    {
        _status = await _storage.GetStatusAsync();
        StatusError = null;
        Rebuild();
    }

    private async Task LoadLimitsAsync()
    {
        var limits = await _config.GetLimitsAsync();
        MaxSizeMb = limits.MaxSizeMb.ToString(Culture);
        MaxRecords = limits.MaxRecords.ToString(Culture);
        RetentionDays = limits.RetentionDays.ToString(Culture);
        MinFreeDiskMb = limits.MinFreeDiskMb.ToString(Culture);
        SelectedLimitAction = LimitActions.First(a => a.Value == limits.LimitAction);
        NotifyAdministrator = limits.NotifyAdministrator;
        StorageDirectory = limits.Directory;
        CompactionHour = limits.CompactionHour?.ToString(Culture);
        CompactionMinFreePercent = limits.CompactionMinFreePercent.ToString(Culture);
        CleanupBatchSize = limits.CleanupBatchSize.ToString(Culture);
    }

    private void Rebuild()
    {
        var local = _status?.Local;
        if (local is not null)
        {
            Records = MqttFormat.Count(local.Records);
            FileSize = MqttFormat.Bytes(local.FileBytes + local.WalBytes);
            FreeDisk = MqttFormat.Bytes(local.FreeDiskBytes);
            WriteRate = MqttFormat.Rate(local.RecordsPerSecond);
            Period = local.Oldest is { } oldest && local.Newest is { } newest
                ? $"{oldest.ToLocalTime():dd/MM/yyyy HH:mm} até {newest.ToLocalTime():dd/MM/yyyy HH:mm}"
                : "Sem registros ainda";
            DatabasePath = local.DatabasePath;
            FileDetail = $"Arquivo {MqttFormat.Bytes(local.FileBytes)} · WAL {MqttFormat.Bytes(local.WalBytes)} · em uso {MqttFormat.Bytes(local.UsedBytes)} · {local.FreePagesPercent.ToString("0.#", Culture)}% de páginas livres";
            Maintenance = $"Última limpeza: {MqttFormat.Time(local.LastCleanup)} ({MqttFormat.Count(local.DeletedByCleanup)} excluído(s), {MqttFormat.Count(local.ArchivedRecords)} arquivado(s)) · Última compactação: {MqttFormat.Time(local.LastCompaction)}";
            Counters = $"{MqttFormat.Count(local.RecordsWritten)} gravado(s) desde o início do motor · {MqttFormat.Count(local.DroppedSamples)} leitura(s) perdida(s) por fila cheia · {MqttFormat.Count(local.RejectedRecords)} não gravado(s) (limite parado ou tabela personalizada ainda sem estrutura)";
            BlockedReason = local.BlockedReason;
            LastError = local.LastError;
        }

        var states = _status?.Destinations.ToDictionary(d => d.DatabaseId) ?? [];
        MqttFormat.Sync(Databases, [.. _databases.Select(db =>
        {
            states.TryGetValue(db.Id, out var s);
            var state = !db.Enabled ? "Desabilitado" : s is null ? "Aguardando o motor" : s.Available ? (s.Recovering ? "Recuperando atraso" : "Conectado") : "Indisponível";
            var buffer = s is null
                ? "—"
                : $"{MqttFormat.Count(s.Pending)} de {MqttFormat.Count(s.BufferCapacity)} ({(s.BufferCapacity > 0 ? 100d * s.Pending / s.BufferCapacity : 0).ToString("0.#", Culture)}%)" +
                  (s.Discarded > 0 ? $" · {MqttFormat.Count(s.Discarded)} descartado(s)" : string.Empty);
            var since = s?.UnavailableSince is { } u ? $" · fora há {MqttFormat.Duration(DateTimeOffset.UtcNow - u)}" : string.Empty;
            return new ExternalDatabaseRow(
                db.Id, db.Name, db.Kind.DisplayName(), $"{db.Host}:{db.Port}/{db.Database}", db.Enabled, s?.Available == true, state + since, buffer,
                s is null ? "—" : MqttFormat.Count(s.Sent), MqttFormat.Ago(s?.LastSync), s?.LastError ?? string.Empty, db);
        })]);

        var names = _databases.ToDictionary(d => d.Id, d => d.Name);
        var tableStates = _status?.Tables.ToDictionary(t => t.TableId) ?? [];
        MqttFormat.Sync(Tables, [.. _tables.Select(t =>
        {
            tableStates.TryGetValue(t.Id, out var s);
            var destination = t.DestinationId is { } id ? names.GetValueOrDefault(id, "(banco excluído)") : "Histórico local";
            var mode = t.TriggerVariableId is null ? $"A cada {t.IntervalMs} ms" : "Por gatilho";
            var state = !t.Enabled ? "Desabilitada" : s is null ? "Aguardando o motor" : s.LastError is null ? "Gravando" : "Com erro";
            return new StorageTableRow(
                t.Id, t.Name, t.TableName, destination, mode + (t.MissingValuePolicy == MissingValuePolicy.LastValid ? " · último válido" : " · nulo se ausente"),
                t.Columns.Count.ToString(Culture), t.Enabled, state, s is null ? "—" : MqttFormat.Count(s.RowsWritten), MqttFormat.Ago(s?.LastRow), s?.LastError ?? string.Empty, t);
        })]);

        MqttFormat.Sync(Alerts, [.. (_status?.Alerts ?? []).Select(a => new AlertRow(MqttFormat.Time(a.Timestamp), a.Severity, a.Message))]);

        var pending = _status?.Destinations.Sum(d => d.Pending) ?? 0;
        SummaryText = _status is null
            ? "Consultando o motor…"
            : $"{(_status.Running ? "Gravação ativa" : "Gravação parada")} · {Records} registro(s) locais · {_databases.Count} banco(s) externo(s), {MqttFormat.Count(pending)} registro(s) no buffer · {_tables.Count} tabela(s) personalizada(s)";
        OnPropertyChanged(nameof(HasNoDatabases));
        OnPropertyChanged(nameof(HasNoTables));
        OnPropertyChanged(nameof(HasNoAlerts));
    }

    private string CurrentUser => _session.Current?.UserName ?? "desconhecido";

    private async Task RunOperationAsync(string title, Func<Task<StorageOperationResult>> operation)
    {
        var auth = _session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            _dialogs.ShowError(title, string.Join("\n", ErrorList.Messages(auth)));
            return;
        }

        IsBusy = true;
        OperationSuccess = null;
        OperationResult = $"{title}…";
        try
        {
            var result = await operation();
            OperationSuccess = result.Success;
            OperationResult = $"{title}: {result.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            OperationSuccess = false;
            OperationResult = $"{title}: falha — {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            _poller.Reset();
        }
    }

    [RelayCommand]
    private void ShowLocalSection() => ShowSection("local");

    [RelayCommand]
    private void ShowExternalSection() => ShowSection("external");

    [RelayCommand]
    private void ShowTablesSection() => ShowSection("tables");

    [RelayCommand]
    private async Task CleanupAsync()
    {
        if (_dialogs.Confirm("Limpar histórico agora", "Aplicar agora a retenção e os limites configurados? Só registros de histórico são excluídos (ou arquivados); configurações, usuários e alarmes nunca são apagados.", "Limpar agora"))
        {
            await RunOperationAsync("Limpeza do histórico", () => _storage.RunCleanupAsync(CurrentUser));
        }
    }

    [RelayCommand]
    private async Task CompactAsync()
    {
        if (_dialogs.Confirm("Compactar histórico", "Compactar o history.db agora? A gravação fica pausada durante a compactação (as leituras ficam na fila em memória). Em bancos grandes pode levar alguns minutos.", "Compactar"))
        {
            await RunOperationAsync("Compactação", () => _storage.CompactAsync(CurrentUser));
        }
    }

    [RelayCommand]
    private Task InspectLocalAsync() => InspectAsync(null, "Histórico local");

    [RelayCommand]
    private Task BrowseLocalAsync() => BrowseAsync(null, "Histórico local");

    [RelayCommand]
    private async Task SaveLimitsAsync()
    {
        LimitsSaved = null;
        var p = new FormParser();
        var limits = new StorageLimits
        {
            MaxSizeMb = ParseLong(p, MaxSizeMb, "Tamanho máximo"),
            MaxRecords = ParseLong(p, MaxRecords, "Máximo de registros"),
            RetentionDays = p.Int(RetentionDays, "Retenção"),
            MinFreeDiskMb = ParseLong(p, MinFreeDiskMb, "Espaço livre mínimo"),
            LimitAction = SelectedLimitAction?.Value ?? StorageLimitAction.DeleteOldest,
            NotifyAdministrator = NotifyAdministrator,
            Directory = string.IsNullOrWhiteSpace(StorageDirectory) ? null : StorageDirectory.Trim(),
            CompactionHour = p.OptionalInt(CompactionHour, "Hora da compactação"),
            CompactionMinFreePercent = p.Int(CompactionMinFreePercent, "Páginas livres para compactar"),
            CleanupBatchSize = p.Int(CleanupBatchSize, "Lote de limpeza"),
        };
        if (p.Errors.Count > 0)
        {
            ErrorList.Show(LimitErrors, p.Errors);
            return;
        }

        var result = await _config.SaveLimitsAsync(limits);
        if (result.IsFailure)
        {
            ErrorList.Show(LimitErrors, ErrorList.Messages(result));
            return;
        }

        LimitErrors.Clear();
        LimitsSaved = $"Limites salvos às {DateTime.Now:HH:mm:ss}. Valem a partir do próximo ciclo de limpeza" +
                      (string.IsNullOrEmpty(limits.Directory) ? "." : "; a pasta nova vale ao reiniciar o motor (os arquivos atuais não são movidos).");
    }

    private static long ParseLong(FormParser p, string? text, string label)
    {
        if (long.TryParse(text?.Trim(), NumberStyles.Integer, Culture, out var value))
        {
            return value;
        }

        p.Errors.Add($"{label}: informe um número inteiro.");
        return 0;
    }

    // ---------- Bancos externos ----------

    [RelayCommand]
    private async Task NewDatabaseAsync()
    {
        if (await _dialogs.EditAsync<ExternalDatabaseEditorViewModel>(vm => vm.InitializeAsync(null), 820, 780) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditDatabaseAsync(ExternalDatabaseRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<ExternalDatabaseEditorViewModel>(vm => vm.InitializeAsync(row.Database), 820, 780) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task TestDatabaseAsync(ExternalDatabaseRow? row)
    {
        if (row is not null)
        {
            await RunOperationAsync($"Teste de {row.Name}", () => _storage.TestDatabaseAsync(row.Id));
        }
    }

    [RelayCommand]
    private Task InspectDatabaseAsync(ExternalDatabaseRow? row) => row is null ? Task.CompletedTask : InspectAsync(row.Id, row.Name);

    [RelayCommand]
    private Task BrowseDatabaseAsync(ExternalDatabaseRow? row) => row is null ? Task.CompletedTask : BrowseAsync(row.Id, row.Name);

    [RelayCommand]
    private async Task ToggleDatabaseAsync(ExternalDatabaseRow? row)
    {
        if (row is null)
        {
            return;
        }

        var result = await _config.SetDatabaseEnabledAsync(row.Id, !row.Enabled);
        if (result.IsFailure)
        {
            _dialogs.ShowError(row.Enabled ? "Desabilitar banco" : "Habilitar banco", string.Join("\n", ErrorList.Messages(result)));
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteDatabaseAsync(ExternalDatabaseRow? row)
    {
        if (row is null || !_dialogs.Confirm(
                "Excluir banco externo",
                $"Excluir o cadastro de \"{row.Name}\" ({row.Endpoint})?\n\nAs tabelas e os dados no banco de destino não são apagados. Registros ainda no buffer offline deste destino deixam de ser enviados.",
                "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.DeleteDatabaseAsync(row.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir banco externo", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        await ReloadAsync();
    }

    // ---------- Tabelas personalizadas ----------

    [RelayCommand]
    private async Task NewTableAsync()
    {
        if (await _dialogs.EditAsync<StorageTableEditorViewModel>(vm => vm.InitializeAsync(null), 980, 800) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditTableAsync(StorageTableRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<StorageTableEditorViewModel>(vm => vm.InitializeAsync(row.Table), 980, 800) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private Task InspectTableAsync(StorageTableRow? row) =>
        row is null ? Task.CompletedTask : InspectAsync(row.Table.DestinationId, row.Destination);

    [RelayCommand]
    private async Task ToggleTableAsync(StorageTableRow? row)
    {
        if (row is null)
        {
            return;
        }

        var result = await _config.SetTableEnabledAsync(row.Id, !row.Enabled);
        if (result.IsFailure)
        {
            _dialogs.ShowError(row.Enabled ? "Desabilitar tabela" : "Habilitar tabela", string.Join("\n", ErrorList.Messages(result)));
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteTableAsync(StorageTableRow? row)
    {
        if (row is null || !_dialogs.Confirm(
                "Excluir tabela personalizada",
                $"Excluir a definição \"{row.Name}\"?\n\nA tabela {row.TableName} e os dados já gravados em {row.Destination} são mantidos; só a gravação para.",
                "Excluir", danger: true))
        {
            return;
        }

        var result = await _config.DeleteTableAsync(row.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir tabela personalizada", string.Join("\n", ErrorList.Messages(result)));
            return;
        }

        await ReloadAsync();
    }

    // ---------- Diálogos compartilhados ----------

    private async Task InspectAsync(Guid? databaseId, string name)
    {
        try
        {
            var vm = await _dialogs.EditAsync<StructurePlanViewModel>(vm => vm.InitializeAsync(databaseId, name), 860, 700);
            if (vm?.ResultMessage is { } message)
            {
                OperationSuccess = true;
                OperationResult = $"Estrutura de {name}: {message}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _dialogs.ShowError("Verificar estrutura", ex.Message);
        }

        _poller.Reset();
    }

    private async Task BrowseAsync(Guid? databaseId, string name)
    {
        try
        {
            await _dialogs.EditAsync<TableBrowserViewModel>(vm => vm.InitializeAsync(databaseId, name), 1100, 720);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _dialogs.ShowError("Visualizar tabelas", ex.Message);
        }
    }
}
