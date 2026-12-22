using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using CodeControl.Application.Devices;
using CodeControl.Application.Storage;
using CodeControl.Application.Variables;
using CodeControl.Core.Storage;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Converters;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Storage;

/// <summary>Banco de destino de uma tabela personalizada: histórico local (Id nulo) ou um banco externo.</summary>
public sealed record DestinationOption(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Uma variável candidata a coluna da tabela.</summary>
public sealed partial class TableColumnRow : ObservableObject
{
    public TableColumnRow(Variable variable, string device)
    {
        Variable = variable;
        Device = device;
        _columnName = SqlIdentifier.Suggest(variable.Name);
    }

    public Variable Variable { get; }

    public string VariableName => Variable.Name;

    public string Device { get; }

    public string DataType => Variable.DataType.ToString();

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _columnName;
}

/// <summary>
/// Tabela personalizada (modelo B, seção 17): uma coluna por variável, uma linha por instante. Salvar só guarda a
/// definição; a tabela é criada no banco depois, por "Verificar estrutura", com prévia dos comandos.
/// </summary>
public sealed partial class StorageTableEditorViewModel(StorageConfigurationService config, VariableService variables, DeviceService devices)
    : ObservableObject, IEditorDialog
{
    private StorageTable? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE80A";

    public string SaveText => "Salvar tabela";

    public StorageTable? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public ObservableCollection<DestinationOption> Destinations { get; } = [];

    public ObservableCollection<TableColumnRow> Columns { get; } = [];

    public ObservableCollection<TriggerVariableOption> TriggerVariables { get; } = [];

    public IReadOnlyList<Option<TriggerEdge>> TriggerEdges { get; } =
        [.. Enum.GetValues<TriggerEdge>().Select(e => new Option<TriggerEdge>(e, DisplayText.For(e)))];

    public IReadOnlyList<Option<MissingValuePolicy>> MissingPolicies { get; } =
    [
        new(MissingValuePolicy.Null, "Gravar nulo (nada é inventado)"),
        new(MissingValuePolicy.LastValid, "Usar o último valor válido dentro da idade máxima"),
    ];

    [ObservableProperty]
    private string _windowTitle = "Nova tabela personalizada";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _tableName = string.Empty;

    [ObservableProperty]
    private DestinationOption? _selectedDestination;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesInterval))]
    private bool _useTrigger;

    [ObservableProperty]
    private string _intervalMs = "1000";

    [ObservableProperty]
    private TriggerVariableOption? _selectedTriggerVariable;

    [ObservableProperty]
    private Option<TriggerEdge>? _selectedTriggerEdge;

    [ObservableProperty]
    private Option<MissingValuePolicy>? _selectedMissingPolicy;

    [ObservableProperty]
    private string _maxAgeMs = "10000";

    [ObservableProperty]
    private bool _includeQualityColumns;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string _selectionText = "Nenhuma variável selecionada";

    /// <summary>Par do RadioButton "A cada intervalo": marcar desliga o gatilho; desmarcar não faz nada (o outro botão decide).</summary>
    public bool UsesInterval
    {
        get => !UseTrigger;
        set
        {
            if (value)
            {
                UseTrigger = false;
            }
        }
    }

    public bool HasTriggerVariables => TriggerVariables.Count > 0;

    public async Task InitializeAsync(StorageTable? table)
    {
        SelectedTriggerEdge = TriggerEdges[0];
        SelectedMissingPolicy = MissingPolicies[0];
        Destinations.Add(new DestinationOption(null, "Histórico local (SQLite)"));
        foreach (var db in await config.ListDatabasesAsync())
        {
            Destinations.Add(new DestinationOption(db.Id, $"{db.Name} ({db.Kind.DisplayName()})"));
        }

        var deviceNames = (await devices.ListAsync()).ToDictionary(d => d.Id, d => d.Name);
        foreach (var v in (await variables.ListAsync()).OrderBy(v => deviceNames.GetValueOrDefault(v.DeviceId), StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new TableColumnRow(v, deviceNames.GetValueOrDefault(v.DeviceId, "—"));
            row.PropertyChanged += OnColumnChanged;
            Columns.Add(row);
            if (v.DataType == Core.Variables.DataType.Boolean)
            {
                TriggerVariables.Add(new TriggerVariableOption(v.Id, $"{row.Device} · {v.Name}"));
            }
        }

        OnPropertyChanged(nameof(HasTriggerVariables));
        SelectedDestination = Destinations[0];
        _original = table;
        if (table is null)
        {
            return;
        }

        var c = CultureInfo.CurrentCulture;
        WindowTitle = $"Editar tabela personalizada — {table.Name}";
        Name = table.Name;
        TableName = table.TableName;
        SelectedDestination = Destinations.FirstOrDefault(d => d.Id == table.DestinationId) ?? Destinations[0];
        UseTrigger = table.TriggerVariableId is not null;
        IntervalMs = table.IntervalMs.ToString(c);
        SelectedTriggerVariable = TriggerVariables.FirstOrDefault(t => t.Id == table.TriggerVariableId);
        SelectedTriggerEdge = TriggerEdges.First(e => e.Value == table.TriggerEdge);
        SelectedMissingPolicy = MissingPolicies.First(m => m.Value == table.MissingValuePolicy);
        MaxAgeMs = table.MaxAgeMs.ToString(c);
        IncludeQualityColumns = table.IncludeQualityColumns;
        Enabled = table.Enabled;
        foreach (var column in table.Columns)
        {
            if (Columns.FirstOrDefault(r => r.Variable.Id == column.VariableId) is { } row)
            {
                row.ColumnName = column.ColumnName;
                row.IsSelected = true;
            }
        }

        // Selecionadas primeiro, na ordem das colunas da tabela.
        var order = table.Columns.Select((col, i) => (col.VariableId, i)).ToDictionary(x => x.VariableId, x => x.i);
        var sorted = Columns.OrderBy(r => order.GetValueOrDefault(r.Variable.Id, int.MaxValue)).ToList();
        Columns.Clear();
        foreach (var row in sorted)
        {
            Columns.Add(row);
        }

        UpdateSelection();
    }

    partial void OnNameChanged(string value)
    {
        if (_original is null && (string.IsNullOrEmpty(TableName) || TableName == SqlIdentifier.Suggest(_lastSuggestedFrom, "Tabela")))
        {
            TableName = SqlIdentifier.Suggest(value, "Tabela");
        }

        _lastSuggestedFrom = value;
    }

    private string? _lastSuggestedFrom;

    private void OnColumnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TableColumnRow.IsSelected))
        {
            UpdateSelection();
        }
    }

    private void UpdateSelection()
    {
        var count = Columns.Count(c => c.IsSelected);
        SelectionText = count == 0 ? "Nenhuma variável selecionada" : $"{count} variável(is) selecionada(s) · {count + 2 + (IncludeQualityColumns ? count : 0)} coluna(s) na tabela";
    }

    partial void OnIncludeQualityColumnsChanged(bool value) => UpdateSelection();

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var row in Columns)
        {
            row.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var row in Columns)
        {
            row.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var p = new FormParser();
        var table = new StorageTable
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            TableName = TableName,
            DestinationId = SelectedDestination?.Id,
            IntervalMs = p.Int(IntervalMs, "Intervalo de gravação", 1000),
            TriggerVariableId = UseTrigger ? SelectedTriggerVariable?.Id : null,
            TriggerEdge = SelectedTriggerEdge?.Value ?? TriggerEdge.Rising,
            MissingValuePolicy = SelectedMissingPolicy?.Value ?? MissingValuePolicy.Null,
            MaxAgeMs = p.Int(MaxAgeMs, "Idade máxima da leitura", 10_000),
            IncludeQualityColumns = IncludeQualityColumns,
            Enabled = Enabled,
            Columns = [.. Columns.Where(c => c.IsSelected).Select(c => new StorageTableColumn(c.Variable.Id, c.ColumnName ?? string.Empty))],
        };
        if (UseTrigger && SelectedTriggerVariable is null)
        {
            p.Errors.Add("Selecione a variável de disparo (booleana).");
        }

        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        var result = await config.SaveTableAsync(table);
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
