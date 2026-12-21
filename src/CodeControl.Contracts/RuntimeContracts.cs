using CodeControl.Core.Devices;
using CodeControl.Core.Values;

namespace CodeControl.Contracts;

// Contratos entre a interface (Desktop) e o motor de aquisição (Runtime).
// O motor pode rodar no CodeControl.Service (padrão a partir da etapa 2, acesso por Named Pipes)
// ou dentro da própria interface (modo integrado). Estes contratos são os mesmos nos dois casos:
// records imutáveis (fáceis de serializar) e uma interface assíncrona.

/// <summary>Onde o motor de aquisição está executando.</summary>
public enum RuntimeHostKind
{
    /// <summary>No processo da interface: fechar a interface para a coleta.</summary>
    Embedded,

    /// <summary>No serviço do Windows, acessado por Named Pipes: a coleta continua sem a interface.</summary>
    Service,
}

/// <summary>Estado da ligação entre a interface e o motor (sempre conectado no modo integrado).</summary>
public sealed record RuntimeConnectionInfo(
    RuntimeHostKind Kind,
    bool IsConnected,
    string Endpoint,
    string? ServerVersion,
    int? ServerProcessId,
    DateTimeOffset? ServerStartedAt,
    double? LastRoundTripMs,
    long Reconnects,
    string? LastError);

/// <summary>Resultado de "Testar conexão" (leitura única, fora do ciclo de aquisição).</summary>
public sealed record ConnectionTestResult(bool Success, string Message, double? ElapsedMs, int GoodValues, int BadValues);

public enum AcquisitionState
{
    Stopped,
    Starting,
    Running,
    Paused,
    Stopping,
}

public enum DeviceConnectionState
{
    Disabled,
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Faulted,
    WaitingData,
}

/// <summary>Último valor conhecido de uma variável, já convertido para engenharia.</summary>
public sealed record VariableSnapshot(
    Guid VariableId,
    Guid DeviceId,
    VariableValue Value,
    double? RawValue,
    DataQuality Quality,
    DateTimeOffset? Timestamp,
    long ReadCount,
    long ErrorCount);

public sealed record DeviceRuntimeStatus(
    Guid DeviceId,
    string DeviceName,
    ProtocolType Protocol,
    DeviceConnectionState State,
    DateTimeOffset? LastCommunication,
    double? LastResponseTimeMs,
    long TotalReads,
    long TotalErrors,
    string? LastError,
    DeviceTraffic? Traffic = null,
    string? Endpoint = null)
{
    public double SuccessRate => TotalReads + TotalErrors == 0 ? 0 : 100.0 * TotalReads / (TotalReads + TotalErrors);
}

/// <summary>Contadores de tráfego de um dispositivo (protocolos que os informam, como o Modbus).</summary>
public sealed record DeviceTraffic(
    long Requests,
    long Responses,
    long Timeouts,
    long Exceptions,
    long BytesSent,
    long BytesReceived,
    string? LastException);

/// <summary>Resultado de uma escrita no equipamento.</summary>
public sealed record WriteValueResult(bool Success, string Message);

public sealed record RuntimeStatistics(
    AcquisitionState State,
    DateTimeOffset? StartedAt,
    double ReadsPerSecond,
    long TotalReads,
    long TotalErrors,
    int QueueLength,
    int QueueCapacity,
    long DroppedSamples,
    int ActiveWorkers);

public sealed class AcquisitionStateChangedEventArgs(AcquisitionState state) : EventArgs
{
    public AcquisitionState State { get; } = state;
}

/// <summary>Operações que a interface pode pedir ao motor de aquisição.</summary>
public interface IRuntimeClient
{
    AcquisitionState State { get; }

    /// <summary>Indica onde o motor roda (ex.: "Integrado à interface" ou "Serviço do Windows").</summary>
    string HostDescription { get; }

    RuntimeHostKind HostKind { get; }

    event EventHandler<AcquisitionStateChangedEventArgs>? StateChanged;

    Task StartAsync(CancellationToken ct = default);

    Task PauseAsync(CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);

    /// <summary>Recarrega o cadastro (dispositivos e variáveis) sem parar os demais dispositivos.</summary>
    Task ReloadConfigurationAsync(CancellationToken ct = default);

    IReadOnlyList<VariableSnapshot> GetVariableSnapshots();

    IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses();

    RuntimeStatistics GetStatistics();

    RuntimeConnectionInfo GetConnectionInfo();

    /// <summary>
    /// Conecta ao dispositivo, lê as variáveis uma vez e desconecta. Executado pelo motor (no serviço,
    /// quando for o caso): a interface nunca abre comunicação com equipamentos.
    /// </summary>
    Task<ConnectionTestResult> TestConnectionAsync(Guid deviceId, CancellationToken ct = default);

    /// <summary>
    /// Grava um valor de engenharia numa variável com escrita liberada. O motor confere de novo, no cadastro,
    /// se a variável aceita escrita, converte para o valor bruto e envia pelo driver do dispositivo.
    /// Quem chama é responsável pela permissão do usuário e pela auditoria (camada Application).
    /// </summary>
    Task<WriteValueResult> WriteValueAsync(Guid variableId, VariableValue value, string user, CancellationToken ct = default);
}

public enum LogSeverity
{
    Debug,
    Information,
    Warning,
    Error,
    Critical,
}

/// <summary>Uma linha de log já formatada, pronta para exibir. Credenciais nunca chegam aqui.</summary>
public sealed record LogEntry(long Sequence, DateTimeOffset Timestamp, LogSeverity Severity, string Category, string Message, string? Exception);

/// <summary>Fonte de logs em tempo real para o painel inferior da interface.</summary>
public interface ILogFeed
{
    event EventHandler<LogEntry>? EntryAdded;

    IReadOnlyList<LogEntry> Snapshot();
}
