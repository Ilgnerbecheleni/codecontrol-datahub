using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Domain.Connections;

/// <summary>
/// Configuração de conexão, separada do cadastro do device.
/// Cada protocolo tem sua subclasse; um novo protocolo adiciona uma nova subclasse.
/// </summary>
public abstract record ConnectionSettings
{
    public abstract ProtocolType Protocol { get; }
}
