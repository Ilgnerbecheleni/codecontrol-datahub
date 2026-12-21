using System.Collections.ObjectModel;
using CodeControl.Application.Devices;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Runtime.Drivers;
using CodeControl.Runtime.Simulator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

public sealed partial class DeviceEditorViewModel(DeviceService devices, IProtocolDriverRegistry drivers) : ObservableObject
{
    private Device? _original;

    public event EventHandler<bool>? CloseRequested;

    public Device? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    /// <summary>Só protocolos com driver instalado podem ser escolhidos nesta versão.</summary>
    public IReadOnlyList<Option<ProtocolType>> Protocols { get; } =
        [.. drivers.SupportedProtocols.Order().Select(p => new Option<ProtocolType>(p, p.DisplayName()))];

    public string PendingProtocolsNote =>
        "Modbus TCP, Modbus RTU e MQTT serão liberados nas etapas 3 e 4. Nesta versão, use o simulador interno.";

    [ObservableProperty]
    private string _windowTitle = "Novo dispositivo";

    [ObservableProperty]
    private bool _isNew = true;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string? _description;

    [ObservableProperty]
    private string? _manufacturer;

    [ObservableProperty]
    private string? _model;

    [ObservableProperty]
    private string? _location;

    [ObservableProperty]
    private string? _group;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSimulator))]
    private Option<ProtocolType>? _selectedProtocol;

    [ObservableProperty]
    private string _pollingIntervalMs = "1000";

    [ObservableProperty]
    private string _timeoutMs = "3000";

    [ObservableProperty]
    private string _retryCount = "3";

    [ObservableProperty]
    private string _reconnectIntervalMs = "5000";

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string _communicationFailureRate = "0";

    [ObservableProperty]
    private string _responseDelayMs = "0";

    [ObservableProperty]
    private string? _auditInfo;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _isSaving;

    public bool IsSimulator => SelectedProtocol?.Value == ProtocolType.Simulator;

    public Task InitializeAsync(Device? device)
    {
        _original = device;
        SelectedProtocol = Protocols[0];
        if (device is null)
        {
            return Task.CompletedTask;
        }

        IsNew = false;
        WindowTitle = $"Editar dispositivo — {device.Name}";
        Name = device.Name;
        Description = device.Description;
        Manufacturer = device.Manufacturer;
        Model = device.Model;
        Location = device.Location;
        Group = device.Group;
        SelectedProtocol = Protocols.FirstOrDefault(p => p.Value == device.Protocol) ?? new Option<ProtocolType>(device.Protocol, device.Protocol.DisplayName());
        PollingIntervalMs = device.PollingIntervalMs.ToString(System.Globalization.CultureInfo.CurrentCulture);
        TimeoutMs = device.TimeoutMs.ToString(System.Globalization.CultureInfo.CurrentCulture);
        RetryCount = device.RetryCount.ToString(System.Globalization.CultureInfo.CurrentCulture);
        ReconnectIntervalMs = device.ReconnectIntervalMs.ToString(System.Globalization.CultureInfo.CurrentCulture);
        Enabled = device.Enabled;
        if (device.Protocol == ProtocolType.Simulator)
        {
            var sim = SimulatorDriver.ReadSettings(device);
            CommunicationFailureRate = FormParser.Format(sim.CommunicationFailureRatePercent);
            ResponseDelayMs = sim.ResponseDelayMs.ToString(System.Globalization.CultureInfo.CurrentCulture);
        }

        AuditInfo = $"Criado em {device.CreatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · Alterado em {device.UpdatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · ID {device.Id}";
        return Task.CompletedTask;
    }

    private bool CanSave() => !IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var parser = new FormParser();
        var device = new Device
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            Description = Description,
            Manufacturer = Manufacturer,
            Model = Model,
            Location = Location,
            Group = Group,
            Protocol = SelectedProtocol?.Value ?? ProtocolType.Simulator,
            ConnectionSettingsJson = _original?.ConnectionSettingsJson,
            PollingIntervalMs = parser.Int(PollingIntervalMs, "Intervalo de aquisição"),
            TimeoutMs = parser.Int(TimeoutMs, "Timeout"),
            RetryCount = parser.Int(RetryCount, "Tentativas"),
            ReconnectIntervalMs = parser.Int(ReconnectIntervalMs, "Intervalo de reconexão"),
            Enabled = Enabled,
        };

        if (IsSimulator)
        {
            var sim = new SimulatorDeviceSettings(
                parser.Double(CommunicationFailureRate, "Taxa de falhas de comunicação"),
                parser.Int(ResponseDelayMs, "Atraso de resposta"));
            parser.Errors.AddRange(SimulatorDeviceSettings.Validate(sim).Select(e => e.Message));
            device.ConnectionSettingsJson = SimulatorDriver.WriteSettings(sim);
        }

        if (parser.Errors.Count > 0)
        {
            ErrorList.Show(Errors, parser.Errors);
            return;
        }

        IsSaving = true;
        try
        {
            var result = IsNew ? await devices.CreateAsync(device) : await devices.UpdateAsync(device);
            if (result.IsFailure)
            {
                ErrorList.Show(Errors, ErrorList.Messages(result));
                return;
            }

            Saved = result.Value;
            CloseRequested?.Invoke(this, true);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
