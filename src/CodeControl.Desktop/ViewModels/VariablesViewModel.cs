using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CodeControl.Application.Configuration;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Converters;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

/// <summary>Filtro "todos" + dispositivos, usado nas telas de variáveis e monitoramento.</summary>
public sealed record DeviceFilter(Guid? Id, string Name)
{
    public static readonly DeviceFilter All = new(null, "Todos os dispositivos");

    public override string ToString() => Name;
}

/// <summary>Base das telas em tabela: carrega linhas de variáveis e aplica busca/filtro via ICollectionView.</summary>
public abstract partial class VariableTableViewModel : DocumentViewModel, IDisposable
{
    private readonly CatalogRefresh _refresh;

    protected VariableTableViewModel(string key, string title, string glyph, DeviceService devices, VariableService variables, IRuntimeClient runtime, IConfigurationChangeNotifier notifier)
        : base(key, title, glyph)
    {
        DeviceService = devices;
        VariableService = variables;
        Runtime = runtime;
        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is VariableRow row && Matches(row);
        View.SortDescriptions.Add(new SortDescription(nameof(VariableRow.DeviceName), ListSortDirection.Ascending));
        View.SortDescriptions.Add(new SortDescription(nameof(VariableRow.Name), ListSortDirection.Ascending));
        _refresh = new CatalogRefresh(notifier, ReloadAsync);
    }

    protected DeviceService DeviceService { get; }

    protected VariableService VariableService { get; }

    protected IRuntimeClient Runtime { get; }

    public ObservableCollection<VariableRow> Rows { get; } = [];

    public ICollectionView View { get; }

    public ObservableCollection<DeviceFilter> DeviceFilters { get; } = [DeviceFilter.All];

    [ObservableProperty]
    private DeviceFilter _selectedDeviceFilter = DeviceFilter.All;

    [ObservableProperty]
    private string? _search;

    [ObservableProperty]
    private int _visibleCount;

    [ObservableProperty]
    private bool _isEmpty = true;

    partial void OnSelectedDeviceFilterChanged(DeviceFilter value) => ApplyFilter();

    partial void OnSearchChanged(string? value) => ApplyFilter();

    protected void ApplyFilter()
    {
        View.Refresh();
        VisibleCount = View.Cast<object>().Count();
    }

    protected virtual bool Matches(VariableRow row)
    {
        if (SelectedDeviceFilter.Id is { } id && row.DeviceId != id)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(Search)
               || row.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase)
               || row.DeviceName.Contains(Search, StringComparison.CurrentCultureIgnoreCase)
               || (row.Group?.Contains(Search, StringComparison.CurrentCultureIgnoreCase) ?? false)
               || row.Address.Contains(Search, StringComparison.CurrentCultureIgnoreCase);
    }

    protected override Task LoadAsync() => ReloadAsync();

    public void Dispose()
    {
        _refresh.Dispose();
        GC.SuppressFinalize(this);
    }

    public override void Close() => Dispose();

    protected async Task ReloadAsync()
    {
        var devices = (await DeviceService.ListAsync()).ToDictionary(d => d.Id);
        var variables = await VariableService.ListAsync();

        var selectedFilter = SelectedDeviceFilter.Id;
        DeviceFilters.Clear();
        DeviceFilters.Add(DeviceFilter.All);
        foreach (var d in devices.Values.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            DeviceFilters.Add(new DeviceFilter(d.Id, d.Name));
        }

        SelectedDeviceFilter = DeviceFilters.FirstOrDefault(f => f.Id == selectedFilter) ?? DeviceFilter.All;

        Rows.Clear();
        foreach (var v in variables)
        {
            Rows.Add(new VariableRow(v, devices.TryGetValue(v.DeviceId, out var d) ? d.Name : "?"));
        }

        IsEmpty = Rows.Count == 0;
        ApplyFilter();
        Refresh();
    }

    public override void Refresh()
    {
        if (Rows.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var snapshots = Runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId);
        foreach (var row in Rows)
        {
            row.Update(snapshots.GetValueOrDefault(row.Id), now);
        }
    }
}

public sealed partial class VariablesViewModel(
    DeviceService devices,
    VariableService variables,
    IRuntimeClient runtime,
    IConfigurationChangeNotifier notifier,
    IDialogService dialogs)
    : VariableTableViewModel("variables", "Variáveis", "\uE8FD", devices, variables, runtime, notifier)
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(DuplicateCommand), nameof(DeleteCommand))]
    private VariableRow? _selected;

    [RelayCommand]
    private Task<Variable?> NewAsync() => dialogs.EditVariableAsync(null, SelectedDeviceFilter.Id ?? Selected?.DeviceId);

    private bool HasSelection() => Selected is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task EditAsync()
    {
        if (Selected is { } row && await VariableService.GetAsync(row.Id) is { } fresh)
        {
            await dialogs.EditVariableAsync(fresh, null);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DuplicateAsync()
    {
        if (Selected is { } row)
        {
            var result = await VariableService.DuplicateAsync(row.Id);
            if (result.IsFailure)
            {
                dialogs.ShowError("Duplicar variável", result.ErrorMessage);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteAsync()
    {
        if (Selected is not { } row ||
            !dialogs.Confirm("Excluir variável", $"Excluir a variável \"{row.Name}\" de \"{row.DeviceName}\"?\n\nEsta ação não pode ser desfeita.", "Excluir", danger: true))
        {
            return;
        }

        var result = await VariableService.DeleteAsync(row.Id);
        if (result.IsFailure)
        {
            dialogs.ShowError("Excluir variável", result.ErrorMessage);
        }
    }
}

public sealed partial class MonitoringViewModel(
    DeviceService devices,
    VariableService variables,
    IRuntimeClient runtime,
    IConfigurationChangeNotifier notifier,
    IDialogService dialogs)
    : VariableTableViewModel("monitoring", "Monitoramento", "\uE7F4", devices, variables, runtime, notifier)
{
    public IReadOnlyList<Option<DataQuality?>> QualityFilters { get; } =
        [new(null, "Todas as qualidades"), .. Enum.GetValues<DataQuality>().Select(q => new Option<DataQuality?>(q, DisplayText.For(q)))];

    [ObservableProperty]
    private Option<DataQuality?>? _selectedQuality;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyValueCommand), nameof(EditCommand), nameof(WriteValueCommand))]
    private VariableRow? _selected;

    [ObservableProperty]
    private int _goodCount;

    [ObservableProperty]
    private int _badCount;

    [ObservableProperty]
    private int _staleCount;

    [ObservableProperty]
    private string _acquisitionText = string.Empty;

    [ObservableProperty]
    private bool _isAcquisitionStopped = true;

    partial void OnSelectedQualityChanged(Option<DataQuality?>? value) => ApplyFilter();

    protected override Task LoadAsync()
    {
        SelectedQuality ??= QualityFilters[0];
        return base.LoadAsync();
    }

    protected override bool Matches(VariableRow row) =>
        base.Matches(row) && (SelectedQuality?.Value is not { } q || row.Quality == q);

    public override void Refresh()
    {
        base.Refresh();
        GoodCount = Rows.Count(r => r.Quality == DataQuality.Good);
        BadCount = Rows.Count(r => r.Quality is DataQuality.Bad or DataQuality.Disconnected);
        StaleCount = Rows.Count(r => r.Quality == DataQuality.Stale);
        AcquisitionText = DisplayText.For(Runtime.State);
        IsAcquisitionStopped = Runtime.State == AcquisitionState.Stopped;

        // Com filtro por qualidade, a qualidade das linhas muda: reaplica o filtro.
        if (SelectedQuality?.Value is not null)
        {
            ApplyFilter();
        }
    }

    private bool HasSelection() => Selected is not null;

    private bool CanWriteValue() => Selected?.Variable.AllowWrite == true;

    /// <summary>Escrita controlada (só variáveis com escrita liberada no cadastro).</summary>
    [RelayCommand(CanExecute = nameof(CanWriteValue))]
    private async Task WriteValueAsync()
    {
        if (Selected is not { } row || await VariableService.GetAsync(row.Id) is not { } fresh)
        {
            return;
        }

        if (dialogs.WriteValue(fresh, row.DeviceName, row.ValueText) is { } message)
        {
            dialogs.ShowInfo("Valor gravado", message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopyValue()
    {
        if (Selected is { } row)
        {
            System.Windows.Clipboard.SetText(row.ValueText);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task EditAsync()
    {
        if (Selected is { } row && await VariableService.GetAsync(row.Id) is { } fresh)
        {
            await dialogs.EditVariableAsync(fresh, null);
        }
    }
}
