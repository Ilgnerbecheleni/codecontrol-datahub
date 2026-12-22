using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Application.Configuration;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

/// <summary>Árvore Projeto → Grupo → Dispositivo, detalhes/diagnóstico do dispositivo e suas variáveis.</summary>
public sealed partial class DevicesViewModel : DocumentViewModel, IDisposable
{
    private readonly DeviceService _devices;
    private readonly VariableService _variables;
    private readonly IRuntimeClient _runtime;
    private readonly IDialogService _dialogs;
    private readonly CatalogRefresh _refresh;

    public DevicesViewModel(
        DeviceService devices,
        VariableService variables,
        IRuntimeClient runtime,
        IDialogService dialogs,
        IConfigurationChangeNotifier notifier)
        : base("devices", "Dispositivos", "\uE772")
    {
        _devices = devices;
        _variables = variables;
        _runtime = runtime;
        _dialogs = dialogs;
        _refresh = new CatalogRefresh(notifier, ReloadAsync);
    }

    public ObservableCollection<GroupNode> Groups { get; } = [];

    public ObservableCollection<VariableRow> Variables { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedDevice), nameof(EndpointText))]
    [NotifyCanExecuteChangedFor(nameof(EditDeviceCommand), nameof(DuplicateDeviceCommand), nameof(DeleteDeviceCommand),
        nameof(ToggleEnabledCommand), nameof(TestConnectionCommand), nameof(NewVariableCommand))]
    private DeviceNode? _selectedNode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditVariableCommand), nameof(DuplicateVariableCommand), nameof(DeleteVariableCommand))]
    private VariableRow? _selectedVariable;

    [ObservableProperty]
    private string _projectName = "Projeto local";

    [ObservableProperty]
    private int _deviceCount;

    [ObservableProperty]
    private string? _testResult;

    [ObservableProperty]
    private bool? _testSuccess;

    [ObservableProperty]
    private string _lastCommunicationText = "—";

    [ObservableProperty]
    private string _responseTimeText = "—";

    [ObservableProperty]
    private string _readsText = "0";

    [ObservableProperty]
    private string _errorsText = "0";

    [ObservableProperty]
    private string _successRateText = "—";

    [ObservableProperty]
    private string _lastErrorText = "Nenhum";

    public bool HasSelection => SelectedNode is not null;

    public Device? SelectedDevice => SelectedNode?.Device;

    /// <summary>Onde está o equipamento (IP:porta, porta serial ou "Simulador interno").</summary>
    public string EndpointText => SelectedDevice is { } device ? CodeControl.Runtime.Drivers.DeviceEndpoint.Describe(device) : "—";

    public bool IsEmpty => DeviceCount == 0;

    protected override Task LoadAsync() => ReloadAsync();

    public void Dispose() => _refresh.Dispose();

    public override void Close() => Dispose();

    /// <summary>Chamado pela árvore (TreeView não tem SelectedItem bindável em duas vias).</summary>
    public void Select(TreeNode? node)
    {
        if (node is DeviceNode device)
        {
            SelectedNode = device;
        }
    }

    partial void OnSelectedNodeChanged(DeviceNode? value)
    {
        TestResult = null;
        TestSuccess = null;
        _ = LoadVariablesAsync();
    }

    private async Task ReloadAsync()
    {
        var selectedId = SelectedNode?.Device.Id;
        var devices = await _devices.ListAsync();
        var variables = await _variables.ListAsync();
        var counts = variables.GroupBy(v => v.DeviceId).ToDictionary(g => g.Key, g => g.Count());

        Groups.Clear();
        foreach (var group in devices.GroupBy(d => d.Group ?? "Sem grupo").OrderBy(g => g.Key == "Sem grupo").ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            Groups.Add(new GroupNode(group.Key, [.. group.Select(d => new DeviceNode(d, counts.GetValueOrDefault(d.Id)))]));
        }

        DeviceCount = devices.Count;
        OnPropertyChanged(nameof(IsEmpty));
        var all = Groups.SelectMany(g => g.Devices).ToList();
        var reselect = all.FirstOrDefault(d => d.Device.Id == selectedId) ?? all.FirstOrDefault();
        if (reselect is not null)
        {
            reselect.IsSelected = true;
        }

        SelectedNode = reselect;
        Refresh();
    }

    private async Task LoadVariablesAsync()
    {
        Variables.Clear();
        if (SelectedNode is not { } node)
        {
            return;
        }

        foreach (var variable in await _variables.ListByDeviceAsync(node.Device.Id))
        {
            Variables.Add(new VariableRow(variable, node.Device.Name));
        }

        Refresh();
    }

    public override void Refresh()
    {
        var statuses = _runtime.GetDeviceStatuses().ToDictionary(s => s.DeviceId);
        foreach (var node in Groups.SelectMany(g => g.Devices))
        {
            node.Update(statuses.GetValueOrDefault(node.Device.Id));
        }

        if (SelectedNode?.Status is { } s)
        {
            LastCommunicationText = s.LastCommunication?.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.CurrentCulture) ?? "—";
            ResponseTimeText = s.LastResponseTimeMs is { } ms ? $"{ms:N1} ms" : "—";
            ReadsText = s.TotalReads.ToString("N0", CultureInfo.CurrentCulture);
            ErrorsText = s.TotalErrors.ToString("N0", CultureInfo.CurrentCulture);
            SuccessRateText = s.TotalReads + s.TotalErrors == 0 ? "—" : $"{s.SuccessRate:N1} %";
            LastErrorText = s.LastError ?? "Nenhum";
        }

        if (Variables.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            var snapshots = _runtime.GetVariableSnapshots().ToDictionary(v => v.VariableId);
            foreach (var row in Variables)
            {
                row.Update(snapshots.GetValueOrDefault(row.Id), now);
            }
        }
    }

    [RelayCommand]
    private async Task NewDeviceAsync()
    {
        var created = await _dialogs.EditDeviceAsync(null);
        if (created is not null)
        {
            await ReloadAsync();
            SelectById(created.Id);
        }
    }

    private bool HasDevice() => SelectedNode is not null;

    [RelayCommand(CanExecute = nameof(HasDevice))]
    private async Task EditDeviceAsync()
    {
        if (SelectedNode is { } node && await _devices.GetAsync(node.Device.Id) is { } fresh)
        {
            await _dialogs.EditDeviceAsync(fresh);
        }
    }

    [RelayCommand(CanExecute = nameof(HasDevice))]
    private async Task DuplicateDeviceAsync()
    {
        if (SelectedNode is not { } node)
        {
            return;
        }

        var result = await _devices.DuplicateAsync(node.Device.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Duplicar dispositivo", result.ErrorMessage);
            return;
        }

        await ReloadAsync();
        SelectById(result.Value.Id);
    }

    [RelayCommand(CanExecute = nameof(HasDevice))]
    private async Task ToggleEnabledAsync()
    {
        if (SelectedNode is not { } node)
        {
            return;
        }

        var result = await _devices.SetEnabledAsync(node.Device.Id, !node.Device.Enabled);
        if (result.IsFailure)
        {
            _dialogs.ShowError(node.Device.Enabled ? "Desabilitar" : "Habilitar", result.ErrorMessage);
        }
    }

    [RelayCommand(CanExecute = nameof(HasDevice))]
    private async Task DeleteDeviceAsync()
    {
        if (SelectedNode is not { } node)
        {
            return;
        }

        var impact = await _devices.GetDeletionImpactAsync(node.Device.Id);
        if (impact.IsFailure)
        {
            _dialogs.ShowError("Excluir dispositivo", impact.ErrorMessage);
            return;
        }

        if (!_dialogs.Confirm("Excluir dispositivo", impact.Value.Describe() + "\n\nEsta ação não pode ser desfeita.", "Excluir", danger: true))
        {
            return;
        }

        var result = await _devices.DeleteAsync(node.Device.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir dispositivo", result.ErrorMessage);
        }
    }

    [RelayCommand(CanExecute = nameof(HasDevice))]
    private async Task TestConnectionAsync()
    {
        if (SelectedNode is not { } node)
        {
            return;
        }

        TestResult = "Testando conexão…";
        TestSuccess = null;
        ConnectionTestResult result;
        try
        {
            // Executado pelo motor (no serviço, quando conectado): a interface não fala com o equipamento.
            result = await Task.Run(() => _runtime.TestConnectionAsync(node.Device.Id));
        }
        catch (InvalidOperationException ex)
        {
            result = new ConnectionTestResult(false, ex.Message, null, 0, 0);
        }

        TestSuccess = result.Success;
        TestResult = result.ElapsedMs is { } ms ? $"{result.Message} ({ms:N0} ms)" : result.Message;
    }

    [RelayCommand(CanExecute = nameof(HasDevice))]
    private async Task NewVariableAsync()
    {
        if (SelectedNode is { } node)
        {
            await _dialogs.EditVariableAsync(null, node.Device.Id);
        }
    }

    private bool HasVariable() => SelectedVariable is not null;

    [RelayCommand(CanExecute = nameof(HasVariable))]
    private async Task EditVariableAsync()
    {
        if (SelectedVariable is { } row && await _variables.GetAsync(row.Id) is { } fresh)
        {
            await _dialogs.EditVariableAsync(fresh, null);
        }
    }

    [RelayCommand(CanExecute = nameof(HasVariable))]
    private async Task DuplicateVariableAsync()
    {
        if (SelectedVariable is { } row)
        {
            var result = await _variables.DuplicateAsync(row.Id);
            if (result.IsFailure)
            {
                _dialogs.ShowError("Duplicar variável", result.ErrorMessage);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasVariable))]
    private async Task DeleteVariableAsync()
    {
        if (SelectedVariable is not { } row ||
            !_dialogs.Confirm("Excluir variável", $"Excluir a variável \"{row.Name}\" de \"{row.DeviceName}\"?\n\nEsta ação não pode ser desfeita.", "Excluir", danger: true))
        {
            return;
        }

        var result = await _variables.DeleteAsync(row.Id);
        if (result.IsFailure)
        {
            _dialogs.ShowError("Excluir variável", result.ErrorMessage);
        }
    }

    private void SelectById(Guid id)
    {
        var node = Groups.SelectMany(g => g.Devices).FirstOrDefault(d => d.Device.Id == id);
        if (node is not null)
        {
            node.IsSelected = true;
            SelectedNode = node;
        }
    }
}
