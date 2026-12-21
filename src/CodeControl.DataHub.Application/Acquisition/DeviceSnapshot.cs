using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>
/// Cópia imutável de uma variável para a aquisição. Os workers rodam em paralelo,
/// então não compartilham a entidade mutável <see cref="Variable"/>.
/// </summary>
public sealed record VariableSnapshot(
    VariableId Id,
    string Name,
    DataType DataType,
    VariableAddress Address,
    AccessMode Access,
    Scaling Scaling)
{
    public static VariableSnapshot From(Variable v) => new(v.Id, v.Name, v.DataType, v.Address, v.Access, v.Scaling);
}

/// <summary>Cópia imutável de um device ativo, com igualdade por valor para detectar mudanças de configuração.</summary>
public sealed class DeviceSnapshot : IEquatable<DeviceSnapshot>
{
    public DeviceSnapshot(
        DeviceId id, string name, ProtocolType protocol, TimeSpan readInterval,
        ConnectionSettings connection, IReadOnlyList<VariableSnapshot> variables)
    {
        Id = id;
        Name = name;
        Protocol = protocol;
        ReadInterval = readInterval;
        Connection = connection;
        Variables = variables;
    }

    public DeviceId Id { get; }

    public string Name { get; }

    public ProtocolType Protocol { get; }

    public TimeSpan ReadInterval { get; }

    public ConnectionSettings Connection { get; }

    public IReadOnlyList<VariableSnapshot> Variables { get; }

    public IReadOnlyList<VariableSnapshot> ReadableVariables => [.. Variables.Where(v => v.Access.CanRead())];

    /// <summary>Retorna null se o device não estiver pronto para aquisição (inativo ou sem conexão).</summary>
    public static DeviceSnapshot? From(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Status != DeviceStatus.Active || device.Connection is null)
        {
            return null;
        }

        return new DeviceSnapshot(
            device.Id, device.Name, device.Protocol, device.ReadInterval, device.Connection,
            [.. device.Variables.Select(VariableSnapshot.From)]);
    }

    public bool Equals(DeviceSnapshot? other) =>
        other is not null &&
        Id == other.Id &&
        Name == other.Name &&
        Protocol == other.Protocol &&
        ReadInterval == other.ReadInterval &&
        Connection.Equals(other.Connection) &&
        Variables.SequenceEqual(other.Variables);

    public override bool Equals(object? obj) => Equals(obj as DeviceSnapshot);

    public override int GetHashCode() => HashCode.Combine(Id, Connection, ReadInterval, Variables.Count);
}
