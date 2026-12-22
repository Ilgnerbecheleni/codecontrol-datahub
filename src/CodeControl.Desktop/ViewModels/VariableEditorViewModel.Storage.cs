using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Core.Storage;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Converters;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CodeControl.Desktop.ViewModels;

/// <summary>Um destino de gravação marcável (banco interno ou um banco externo cadastrado).</summary>
public sealed partial class StorageTargetOption(Guid? databaseId, string name, string detail) : ObservableObject
{
    public Guid? DatabaseId { get; } = databaseId;

    public string Name { get; } = name;

    public string Detail { get; } = detail;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed record TriggerVariableOption(Guid Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Seção "Armazenamento" do editor de variável (seção 18 da especificação).</summary>
public sealed partial class VariableEditorViewModel
{
    public IReadOnlyList<Option<StoragePolicy>> StoragePolicies { get; } =
        [.. Enum.GetValues<StoragePolicy>().Select(p => new Option<StoragePolicy>(p, DisplayText.For(p)))];

    public IReadOnlyList<Option<ConditionOperator>> ConditionOperators { get; } =
        [.. Enum.GetValues<ConditionOperator>().Select(o => new Option<ConditionOperator>(o, DisplayText.For(o)))];

    public IReadOnlyList<Option<TriggerEdge>> TriggerEdges { get; } =
        [.. Enum.GetValues<TriggerEdge>().Select(e => new Option<TriggerEdge>(e, DisplayText.For(e)))];

    public ObservableCollection<StorageTargetOption> StorageTargetOptions { get; } = [];

    public ObservableCollection<TriggerVariableOption> TriggerVariables { get; } = [];

    [ObservableProperty]
    private bool _storeHistory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesInterval), nameof(UsesDeadband), nameof(UsesPercent), nameof(UsesMaxInterval), nameof(UsesEvent), nameof(UsesTrigger), nameof(PolicyHint))]
    private Option<StoragePolicy>? _selectedPolicy;

    [ObservableProperty]
    private string? _storageIntervalMs = "1000";

    [ObservableProperty]
    private string _storageDeadband = "0";

    [ObservableProperty]
    private string _percentChange = "5";

    [ObservableProperty]
    private string _maxIntervalMs = "60000";

    [ObservableProperty]
    private Option<ConditionOperator>? _selectedOperator;

    [ObservableProperty]
    private string _eventThreshold = "0";

    [ObservableProperty]
    private TriggerVariableOption? _selectedTriggerVariable;

    [ObservableProperty]
    private Option<TriggerEdge>? _selectedTriggerEdge;

    [ObservableProperty]
    private string? _retentionDays;

    [ObservableProperty]
    private string? _maxRecords;

    public bool UsesInterval => SelectedPolicy?.Value is StoragePolicy.Periodic or StoragePolicy.Event;

    public bool UsesDeadband => SelectedPolicy?.Value is StoragePolicy.Deadband or StoragePolicy.Hybrid;

    public bool UsesPercent => SelectedPolicy?.Value == StoragePolicy.Percent;

    public bool UsesMaxInterval => SelectedPolicy?.Value == StoragePolicy.Hybrid;

    public bool UsesEvent => SelectedPolicy?.Value == StoragePolicy.Event;

    public bool UsesTrigger => SelectedPolicy?.Value == StoragePolicy.Trigger;

    public string PolicyHint => SelectedPolicy?.Value switch
    {
        StoragePolicy.Periodic => "Grava um registro a cada intervalo, com o último valor lido.",
        StoragePolicy.OnChange => "Grava quando o valor ou a qualidade mudam.",
        StoragePolicy.Deadband => "Grava quando o valor varia pelo menos o deadband em relação ao último registro.",
        StoragePolicy.Percent => "Grava quando o valor varia pelo menos o percentual informado em relação ao último registro.",
        StoragePolicy.Event => "Grava enquanto a condição for verdadeira (no máximo uma vez por intervalo) e uma vez quando ela termina.",
        StoragePolicy.Trigger => "Grava o valor desta variável quando a variável de disparo muda de estado.",
        StoragePolicy.Hybrid => "Grava por alteração (respeitando o deadband) e também após o intervalo máximo sem gravação.",
        _ => string.Empty,
    } + " A primeira leitura e toda mudança de qualidade sempre são gravadas.";

    private async Task InitializeStorageAsync(Variable? variable)
    {
        SelectedPolicy = StoragePolicies[0];
        SelectedOperator = ConditionOperators[0];
        SelectedTriggerEdge = TriggerEdges[0];

        StorageTargetOptions.Add(new StorageTargetOption(null, "Banco interno (SQLite)", "Histórico local, sempre disponível"));
        foreach (var db in await storage.ListDatabasesAsync())
        {
            StorageTargetOptions.Add(new StorageTargetOption(db.Id, db.Name, $"{db.Kind.DisplayName()} · {db.Endpoint}{(db.Enabled ? string.Empty : " · desabilitado")}"));
        }

        foreach (var v in (await variables.ListAsync()).Where(v => v.DataType == DataType.Boolean && v.Id != variable?.Id).OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            TriggerVariables.Add(new TriggerVariableOption(v.Id, v.Name));
        }

        var targets = variable is null ? StorageTargetSet.Default : StorageTargetSet.Parse(variable.StorageTargets);
        foreach (var option in StorageTargetOptions)
        {
            option.IsSelected = option.DatabaseId is { } id ? targets.External.Contains(id) : targets.Local;
        }

        if (variable is null)
        {
            return;
        }

        var settings = VariableStorageSettings.Read(variable.StorageSettingsJson);
        StoreHistory = variable.StoreHistory;
        SelectedPolicy = StoragePolicies.First(p => p.Value == settings.Policy);
        StorageIntervalMs = (variable.StorageIntervalMs ?? 1000).ToString(CultureInfo.CurrentCulture);
        StorageDeadband = FormParser.Format(variable.Deadband);
        PercentChange = FormParser.Format(settings.PercentChange);
        MaxIntervalMs = settings.MaxIntervalMs.ToString(CultureInfo.CurrentCulture);
        SelectedOperator = ConditionOperators.First(o => o.Value == settings.EventOperator);
        EventThreshold = FormParser.Format(settings.EventThreshold);
        SelectedTriggerVariable = TriggerVariables.FirstOrDefault(t => t.Id == settings.TriggerVariableId);
        SelectedTriggerEdge = TriggerEdges.First(e => e.Value == settings.TriggerEdge);
        RetentionDays = settings.RetentionDays?.ToString(CultureInfo.CurrentCulture);
        MaxRecords = settings.MaxRecords?.ToString(CultureInfo.CurrentCulture);
    }

    private void ApplyStorage(Variable variable, FormParser p)
    {
        var policy = SelectedPolicy?.Value ?? StoragePolicy.Periodic;
        variable.StoreHistory = StoreHistory;
        variable.StorageIntervalMs = p.OptionalInt(StorageIntervalMs, "Intervalo de armazenamento");
        variable.Deadband = p.Double(StorageDeadband, "Deadband");
        long? maxRecords = null;
        if (!string.IsNullOrWhiteSpace(MaxRecords))
        {
            if (long.TryParse(MaxRecords.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var parsed))
            {
                maxRecords = parsed;
            }
            else
            {
                p.Errors.Add("Limite de registros: informe um número inteiro.");
            }
        }

        variable.StorageSettingsJson = new VariableStorageSettings
        {
            Policy = policy,
            PercentChange = p.Double(PercentChange, "Variação percentual", 5),
            MaxIntervalMs = p.Int(MaxIntervalMs, "Intervalo máximo sem gravação", 60_000),
            EventOperator = SelectedOperator?.Value ?? ConditionOperator.GreaterThan,
            EventThreshold = p.Double(EventThreshold, "Valor da condição"),
            TriggerVariableId = SelectedTriggerVariable?.Id,
            TriggerEdge = SelectedTriggerEdge?.Value ?? TriggerEdge.Rising,
            RetentionDays = p.OptionalInt(RetentionDays, "Retenção (dias)"),
            MaxRecords = maxRecords,
        }.Write();

        var local = StorageTargetOptions.Any(o => o.DatabaseId is null && o.IsSelected);
        var external = StorageTargetOptions.Where(o => o.DatabaseId is not null && o.IsSelected).Select(o => o.DatabaseId!.Value).ToList();
        variable.StorageTargets = new StorageTargetSet(local, external).Format();
    }
}
