using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Converters;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CodeControl.Desktop.ViewModels;

/// <summary>
/// Linha de variável com valor em tempo real. Só dispara PropertyChanged quando o valor mostrado muda,
/// para não redesenhar a tabela à toa.
/// </summary>
public sealed partial class VariableRow(Variable variable, string deviceName) : ObservableObject
{
    public Variable Variable { get; private set; } = variable;

    public Guid Id => Variable.Id;

    public Guid DeviceId => Variable.DeviceId;

    public string DeviceName { get; } = deviceName;

    public string Name => Variable.Name;

    public string? Group => Variable.Group;

    public string Address => string.IsNullOrWhiteSpace(Variable.Address) ? SimulationText : Variable.Address;

    public string DataType => Variable.DataType.ToString();

    public string? Unit => Variable.Unit;

    public string ScalingText => DisplayText.For(Variable.ScalingMode);

    public string IntervalText => Variable.AcquisitionIntervalMs is { } ms ? $"{ms} ms" : "Padrão";

    public bool Enabled => Variable.Enabled;

    public string HistoryText => Variable.StoreHistory ? "Sim" : "Não";

    public string AlarmText => Variable.AlarmsEnabled ? "Configurado" : "—";

    private string SimulationText => Variable.Simulation is { } s ? $"sim:{DisplayText.For(s.Signal).ToLowerInvariant()}" : "—";

    [ObservableProperty]
    private string _valueText = "—";

    [ObservableProperty]
    private string _rawText = "—";

    [ObservableProperty]
    private DataQuality _quality = DataQuality.Waiting;

    [ObservableProperty]
    private string _qualityText = "WAITING";

    [ObservableProperty]
    private string _timestampText = "—";

    [ObservableProperty]
    private string _ageText = "—";

    public double? NumericValue { get; private set; }

    public void Update(VariableSnapshot? snapshot, DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return;
        }

        var value = snapshot.Value.HasValue ? snapshot.Value.Format(Variable.Decimals) : "—";
        if (value != ValueText)
        {
            ValueText = value;
        }

        NumericValue = snapshot.Value.AsDouble();
        var raw = snapshot.RawValue is { } r ? r.ToString("0.####", CultureInfo.CurrentCulture) : "—";
        if (raw != RawText)
        {
            RawText = raw;
        }

        if (snapshot.Quality != Quality)
        {
            Quality = snapshot.Quality;
            QualityText = DisplayText.For(snapshot.Quality);
        }

        if (snapshot.Timestamp is { } ts)
        {
            var text = ts.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture);
            if (text != TimestampText)
            {
                TimestampText = text;
            }

            var age = now - ts;
            var ageText = age.TotalSeconds < 1 ? $"{Math.Max(0, age.TotalMilliseconds):N0} ms"
                : age.TotalMinutes < 1 ? $"{age.TotalSeconds:N1} s"
                : age.TotalHours < 1 ? $"{age.TotalMinutes:N0} min"
                : $"{age.TotalHours:N0} h";
            if (ageText != AgeText)
            {
                AgeText = ageText;
            }
        }
    }
}

/// <summary>Nó da árvore de dispositivos (pasta/grupo ou dispositivo).</summary>
public abstract partial class TreeNode : ObservableObject
{
    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private bool _isSelected;

    public abstract string Text { get; }
}

public sealed class GroupNode(string name, IReadOnlyList<DeviceNode> devices) : TreeNode
{
    public override string Text { get; } = name;

    public IReadOnlyList<DeviceNode> Devices { get; } = devices;

    public string CountText => $"{Devices.Count}";
}

public sealed partial class DeviceNode(Device device, int variableCount) : TreeNode
{
    public Device Device { get; } = device;

    public override string Text => Device.Name;

    public int VariableCount { get; } = variableCount;

    public string ProtocolText => Device.Protocol.DisplayName();

    [ObservableProperty]
    private DeviceConnectionState _state = device.Enabled ? DeviceConnectionState.Disconnected : DeviceConnectionState.Disabled;

    [ObservableProperty]
    private string _stateText = DisplayText.For(device.Enabled ? DeviceConnectionState.Disconnected : DeviceConnectionState.Disabled);

    [ObservableProperty]
    private DeviceRuntimeStatus? _status;

    public void Update(DeviceRuntimeStatus? status)
    {
        if (status is null)
        {
            return;
        }

        Status = status;
        if (status.State != State)
        {
            State = status.State;
            StateText = DisplayText.For(status.State);
        }
    }
}
