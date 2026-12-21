using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.Runtime.Drivers;

/// <summary>Valor como veio do equipamento, antes da conversão de engenharia.</summary>
public sealed record DriverReadResult(Guid VariableId, VariableValue RawValue, DataQuality Quality, DateTimeOffset? SourceTimestamp = null, string? Error = null)
{
    public static DriverReadResult Failed(Guid variableId, string error, DataQuality quality = DataQuality.Bad) =>
        new(variableId, VariableValue.None, quality, null, error);
}

/// <summary>
/// Contrato comum de todo protocolo (seção 31 da especificação). Um driver por dispositivo;
/// o motor de aquisição não conhece detalhes de Modbus, MQTT ou do simulador.
/// Uma exceção em <see cref="ConnectAsync"/> ou <see cref="ReadAsync"/> significa perda de comunicação
/// (o motor reconecta). Falha de uma variável isolada volta como <see cref="DataQuality.Bad"/> no resultado.
/// </summary>
public interface IProtocolDriver : IAsyncDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken ct);

    Task DisconnectAsync(CancellationToken ct);

    Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct);

    /// <summary>
    /// true quando o próprio driver aplica o timeout do dispositivo a cada requisição (ex.: Modbus, em que
    /// um ciclo pode ter várias). Nesse caso o motor não limita o ciclo inteiro ao timeout de uma requisição.
    /// </summary>
    bool HandlesRequestTimeouts => false;

    /// <summary>
    /// true em protocolos orientados a eventos (MQTT): <see cref="ReadAsync"/> devolve só as variáveis que
    /// receberam mensagem desde a última chamada. As demais mantêm o último valor e viram STALE pelo
    /// tempo limite de atualização da variável, em vez de BAD a cada ciclo.
    /// </summary>
    bool ReportsOnlyChanges => false;

    /// <summary>Grava um valor <b>bruto</b> no equipamento. Protocolos sem escrita lançam <see cref="NotSupportedException"/>.</summary>
    Task WriteAsync(Variable variable, VariableValue rawValue, CancellationToken ct) =>
        throw new NotSupportedException("Este protocolo não suporta escrita.");
}

/// <summary>Driver que expõe contadores de tráfego para o diagnóstico.</summary>
public interface ITrafficReporter
{
    DeviceTraffic Traffic { get; }
}

/// <summary>Fábrica de drivers de um protocolo. Adicionar um protocolo = registrar um novo provider no DI.</summary>
public interface IProtocolDriverProvider
{
    ProtocolType Protocol { get; }

    IProtocolDriver Create(Device device);
}

public interface IProtocolDriverRegistry
{
    IReadOnlyCollection<ProtocolType> SupportedProtocols { get; }

    bool Supports(ProtocolType protocol);

    IProtocolDriver Create(Device device);
}

public sealed class ProtocolDriverRegistry(IEnumerable<IProtocolDriverProvider> providers) : IProtocolDriverRegistry
{
    private readonly Dictionary<ProtocolType, IProtocolDriverProvider> _providers = providers.ToDictionary(p => p.Protocol);

    public IReadOnlyCollection<ProtocolType> SupportedProtocols => _providers.Keys;

    public bool Supports(ProtocolType protocol) => _providers.ContainsKey(protocol);

    public IProtocolDriver Create(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return _providers.TryGetValue(device.Protocol, out var provider)
            ? provider.Create(device)
            : throw new NotSupportedException($"Não há driver instalado para {device.Protocol.DisplayName()} nesta versão.");
    }
}
