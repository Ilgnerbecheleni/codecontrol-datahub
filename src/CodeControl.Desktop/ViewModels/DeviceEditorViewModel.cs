using System.Collections.ObjectModel;
using CodeControl.Application.Devices;
using System.Globalization;
using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Rockwell;
using CodeControl.Application.Mqtt;
using CodeControl.Desktop.ViewModels.Mqtt;
using CodeControl.Core.Simulation;
using CodeControl.Runtime.Drivers;
using CodeControl.Runtime.Simulator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

public sealed partial class DeviceEditorViewModel(DeviceService devices, IProtocolDriverRegistry drivers, MqttConfigurationService mqtt) : ObservableObject
{
    private Device? _original;

    public event EventHandler<bool>? CloseRequested;

    public Device? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    /// <summary>Só protocolos com driver instalado podem ser escolhidos nesta versão.</summary>
    public IReadOnlyList<Option<ProtocolType>> Protocols { get; } =
        [.. drivers.SupportedProtocols.Order().Select(p => new Option<ProtocolType>(p, p.DisplayName()))];

    public string ProtocolNote => IsMqtt
        ? "MQTT não faz leitura cíclica: cada variável assina um tópico e é atualizada quando chega mensagem. O intervalo de aquisição serve de referência para marcar STALE (3× o intervalo, se a variável não definir outro limite)."
        : string.Empty;

    public ObservableCollection<MqttSourceOption> MqttSources { get; } = [];

    public IReadOnlyList<Option<int>> MqttQosOptions { get; } = QosChoices.All;

    [ObservableProperty]
    private MqttSourceOption? _selectedMqttSource;

    [ObservableProperty]
    private Option<int>? _selectedMqttQos;

    public IReadOnlyList<Option<ModbusByteOrder>> ByteOrders { get; } =
    [
        new(ModbusByteOrder.ABCD, "ABCD — padrão Modbus (big-endian)"),
        new(ModbusByteOrder.CDAB, "CDAB — palavras invertidas"),
        new(ModbusByteOrder.BADC, "BADC — bytes invertidos"),
        new(ModbusByteOrder.DCBA, "DCBA — little-endian"),
    ];

    public IReadOnlyList<Option<SerialParity>> Parities { get; } =
        [new(SerialParity.None, "Nenhuma"), new(SerialParity.Even, "Par"), new(SerialParity.Odd, "Ímpar")];

    public IReadOnlyList<Option<SerialStopBits>> StopBitOptions { get; } =
        [new(SerialStopBits.One, "1"), new(SerialStopBits.Two, "2")];

    public IReadOnlyList<string> BaudRates { get; } = ["1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200"];

    /// <summary>Portas seriais existentes neste computador (só lista; não abre nenhuma).</summary>
    public IReadOnlyList<string> SerialPorts { get; } = [.. System.IO.Ports.SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase)];

    [ObservableProperty]
    private string _host = "192.168.0.10";

    [ObservableProperty]
    private string _tcpPort = "502";

    [ObservableProperty]
    private string _serialPortName = "COM1";

    [ObservableProperty]
    private string _baudRate = "9600";

    [ObservableProperty]
    private Option<SerialParity>? _selectedParity;

    [ObservableProperty]
    private string _dataBits = "8";

    [ObservableProperty]
    private Option<SerialStopBits>? _selectedStopBits;

    [ObservableProperty]
    private string _unitId = "1";

    [ObservableProperty]
    private Option<ModbusByteOrder>? _selectedByteOrder;

    [ObservableProperty]
    private string _maxRegistersPerRequest = "125";

    [ObservableProperty]
    private string _maxGap = "10";

    [ObservableProperty]
    private bool _logTraffic;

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
    [NotifyPropertyChangedFor(nameof(IsSimulator), nameof(IsModbus), nameof(IsModbusTcp), nameof(IsModbusRtu), nameof(UnitIdLabel), nameof(IsMqtt), nameof(IsRockwell), nameof(ProtocolNote))]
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

    public bool IsModbus => SelectedProtocol?.Value.IsModbus() == true;

    public bool IsModbusTcp => SelectedProtocol?.Value == ProtocolType.ModbusTcp;

    public bool IsMqtt => SelectedProtocol?.Value == ProtocolType.Mqtt;

    public bool IsRockwell => SelectedProtocol?.Value == ProtocolType.EtherNetIp;

    public IReadOnlyList<Option<RockwellPlcFamily>> RockwellFamilies { get; } =
    [
        new(RockwellPlcFamily.CompactLogix, "CompactLogix (1769 / 5069)"),
        new(RockwellPlcFamily.ControlLogix, "ControlLogix (1756)"),
        new(RockwellPlcFamily.Micro800, "Micro800 (Micro820 / 850 / 870)"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RockwellNeedsPath))]
    private Option<RockwellPlcFamily>? _selectedRockwellFamily;

    [ObservableProperty]
    private string _rockwellHost = new RockwellDeviceSettings().Host;

    [ObservableProperty]
    private string _rockwellPort = RockwellDeviceSettings.DefaultPort.ToString(CultureInfo.CurrentCulture);

    [ObservableProperty]
    private string _rockwellPath = "1,0";

    [ObservableProperty]
    private bool _rockwellConnectedMessaging = true;

    public bool RockwellNeedsPath => SelectedRockwellFamily?.Value != RockwellPlcFamily.Micro800;

    partial void OnSelectedProtocolChanged(Option<ProtocolType>? value)
    {
        // Sensores MQTT costumam publicar a cada vários segundos: um intervalo maior evita STALE falso.
        if (IsNew && value?.Value == ProtocolType.Mqtt && PollingIntervalMs == "1000")
        {
            PollingIntervalMs = "10000";
        }
    }

    public bool IsModbusRtu => SelectedProtocol?.Value == ProtocolType.ModbusRtu;

    public string UnitIdLabel => IsModbusRtu ? "Endereço do escravo (1 a 247) *" : "Unit ID (0 a 255) *";

    public async Task InitializeAsync(Device? device)
    {
        MqttSources.Add(new MqttSourceOption(null, "Broker interno do DataHub"));
        foreach (var connection in await mqtt.ListConnectionsAsync())
        {
            MqttSources.Add(new MqttSourceOption(connection.Id, $"{connection.Name} ({connection.Endpoint}){(connection.Enabled ? string.Empty : " · desabilitada")}"));
        }

        SelectedMqttSource = MqttSources[0];
        SelectedMqttQos = MqttQosOptions[1];
        _original = device;
        SelectedProtocol = Protocols[0];
        LoadModbus(new ModbusDeviceSettings { PortName = SerialPorts.Count > 0 ? SerialPorts[0] : "COM1" });
        LoadRockwell(new RockwellDeviceSettings());
        if (device is null)
        {
            return;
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

        if (device.Protocol.IsModbus())
        {
            LoadModbus(ModbusDeviceSettings.Read(device.ConnectionSettingsJson));
        }

        if (device.Protocol == ProtocolType.EtherNetIp)
        {
            LoadRockwell(RockwellDeviceSettings.Read(device.ConnectionSettingsJson));
        }

        if (device.Protocol == ProtocolType.Mqtt)
        {
            var settings = MqttDeviceSettings.Read(device.ConnectionSettingsJson);
            SelectedMqttSource = MqttSources.FirstOrDefault(s => s.Id == settings.ConnectionId)
                                 ?? new MqttSourceOption(settings.ConnectionId, "(conexão excluída)");
            SelectedMqttQos = MqttQosOptions.FirstOrDefault(q => q.Value == settings.Qos) ?? MqttQosOptions[1];
        }

        AuditInfo = $"Criado em {device.CreatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · Alterado em {device.UpdatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · ID {device.Id}";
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

        if (IsModbus)
        {
            var modbus = new ModbusDeviceSettings
            {
                Host = Host.Trim(),
                Port = parser.Int(TcpPort, "Porta TCP"),
                PortName = SerialPortName.Trim(),
                BaudRate = parser.Int(BaudRate, "Velocidade"),
                Parity = SelectedParity?.Value ?? SerialParity.None,
                DataBits = parser.Int(DataBits, "Bits de dados"),
                StopBits = SelectedStopBits?.Value ?? SerialStopBits.One,
                UnitId = parser.Int(UnitId, IsModbusRtu ? "Endereço do escravo" : "Unit ID"),
                ByteOrder = SelectedByteOrder?.Value ?? ModbusByteOrder.ABCD,
                MaxRegistersPerRequest = parser.Int(MaxRegistersPerRequest, "Máximo de registradores por leitura"),
                MaxGap = parser.Int(MaxGap, "Intervalo máximo para agrupar"),
                LogTraffic = LogTraffic,
            };
            device.ConnectionSettingsJson = modbus.Write();
        }

        if (IsRockwell)
        {
            device.ConnectionSettingsJson = new RockwellDeviceSettings
            {
                Host = RockwellHost.Trim(),
                Port = parser.Int(RockwellPort, "Porta TCP"),
                Family = SelectedRockwellFamily?.Value ?? RockwellPlcFamily.CompactLogix,
                Path = RockwellNeedsPath ? RockwellPath.Replace(" ", string.Empty, StringComparison.Ordinal) : string.Empty,
                UseConnectedMessaging = RockwellConnectedMessaging,
            }.Write();
        }

        if (IsMqtt)
        {
            device.ConnectionSettingsJson = new MqttDeviceSettings { ConnectionId = SelectedMqttSource?.Id, Qos = SelectedMqttQos?.Value ?? 1 }.Write();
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

    private void LoadModbus(ModbusDeviceSettings settings)
    {
        Host = settings.Host;
        TcpPort = settings.Port.ToString(CultureInfo.CurrentCulture);
        SerialPortName = settings.PortName;
        BaudRate = settings.BaudRate.ToString(CultureInfo.CurrentCulture);
        SelectedParity = Parities.First(p => p.Value == settings.Parity);
        DataBits = settings.DataBits.ToString(CultureInfo.CurrentCulture);
        SelectedStopBits = StopBitOptions.First(p => p.Value == settings.StopBits);
        UnitId = settings.UnitId.ToString(CultureInfo.CurrentCulture);
        SelectedByteOrder = ByteOrders.First(o => o.Value == settings.ByteOrder);
        MaxRegistersPerRequest = settings.MaxRegistersPerRequest.ToString(CultureInfo.CurrentCulture);
        MaxGap = settings.MaxGap.ToString(CultureInfo.CurrentCulture);
        LogTraffic = settings.LogTraffic;
    }

    private void LoadRockwell(RockwellDeviceSettings settings)
    {
        RockwellHost = settings.Host;
        RockwellPort = settings.Port.ToString(CultureInfo.CurrentCulture);
        SelectedRockwellFamily = RockwellFamilies.First(f => f.Value == settings.Family);
        RockwellPath = string.IsNullOrWhiteSpace(settings.Path) ? "1,0" : settings.Path;
        RockwellConnectedMessaging = settings.UseConnectedMessaging;
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
