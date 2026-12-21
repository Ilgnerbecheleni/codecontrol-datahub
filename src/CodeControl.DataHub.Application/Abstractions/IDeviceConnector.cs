using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;

namespace CodeControl.DataHub.Application.Abstractions;

public enum ConnectorStatus
{
    Disconnected,
    Connecting,
    Connected,

    /// <summary>Perdeu a conexão e está aguardando o backoff para tentar de novo.</summary>
    Reconnecting,

    /// <summary>Esgotou as tentativas (ou protocolo não suportado). Aguarda o cooldown.</summary>
    Faulted,
}

/// <summary>
/// Porta de comunicação com um device. Uma instância por device.
/// Implementações não devem lançar exceção por falha de leitura de uma variável:
/// devolvem a leitura com <see cref="Quality.Bad"/> ou <see cref="Quality.Timeout"/>.
/// Exceções ficam para falhas de conexão, que o worker trata com reconexão.
/// </summary>
public interface IDeviceConnector : IAsyncDisposable
{
    ConnectorStatus Status { get; }

    Task ConnectAsync(CancellationToken ct);

    Task DisconnectAsync(CancellationToken ct);

    /// <summary>Leitura por polling. Retorna uma leitura por variável pedida, na mesma ordem.</summary>
    Task<IReadOnlyList<RawReading>> ReadAsync(IReadOnlyList<VariableSnapshot> variables, CancellationToken ct);

    /// <summary>Escreve um valor já em unidade de engenharia. O conector aplica a escala inversa.</summary>
    Task<Result> WriteAsync(VariableSnapshot variable, ReadingValue value, CancellationToken ct);
}

/// <summary>Conectores orientados a evento (ex.: MQTT) entregam leituras por assinatura em vez de polling.</summary>
public interface ISubscribableConnector : IDeviceConnector
{
    IAsyncEnumerable<RawReading> SubscribeAsync(IReadOnlyList<VariableSnapshot> variables, CancellationToken ct);
}

/// <summary>Um provider por protocolo. Adicionar um protocolo = nova implementação + registro no DI.</summary>
public interface IConnectorProvider
{
    ProtocolType Protocol { get; }

    IDeviceConnector Create(DeviceSnapshot device);
}

public interface IDeviceConnectorFactory
{
    bool Supports(ProtocolType protocol);

    /// <exception cref="NotSupportedException">Nenhum provider registrado para o protocolo.</exception>
    IDeviceConnector Create(DeviceSnapshot device);
}
