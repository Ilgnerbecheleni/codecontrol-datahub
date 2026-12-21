using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Domain.Variables;

/// <summary>Endereço de uma variável, específico de cada protocolo.</summary>
public abstract record VariableAddress
{
    public abstract ProtocolType Protocol { get; }
}
