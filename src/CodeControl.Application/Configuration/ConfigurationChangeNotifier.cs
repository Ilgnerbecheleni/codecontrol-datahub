namespace CodeControl.Application.Configuration;

public enum ConfigurationChangeKind
{
    DeviceAdded,
    DeviceUpdated,
    DeviceDeleted,
    VariableAdded,
    VariableUpdated,
    VariableDeleted,
    MqttChanged,
    StorageChanged,
    AlarmsChanged,
}

public sealed class ConfigurationChangedEventArgs(ConfigurationChangeKind kind, Guid entityId) : EventArgs
{
    public ConfigurationChangeKind Kind { get; } = kind;

    public Guid EntityId { get; } = entityId;
}

/// <summary>
/// Avisa quem precisar (motor de aquisição, telas abertas) que o cadastro mudou.
/// É o equivalente a um EventEmitter do Node: um evento .NET com assinantes.
/// </summary>
public interface IConfigurationChangeNotifier
{
    event EventHandler<ConfigurationChangedEventArgs>? Changed;

    void Notify(ConfigurationChangeKind kind, Guid entityId);
}

public sealed class ConfigurationChangeNotifier : IConfigurationChangeNotifier
{
    public event EventHandler<ConfigurationChangedEventArgs>? Changed;

    public void Notify(ConfigurationChangeKind kind, Guid entityId) =>
        Changed?.Invoke(this, new ConfigurationChangedEventArgs(kind, entityId));
}
