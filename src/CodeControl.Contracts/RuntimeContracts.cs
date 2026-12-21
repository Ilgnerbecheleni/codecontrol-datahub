using CodeControl.Core.Devices;
using CodeControl.Core.Values;

namespace CodeControl.Contracts;

// Contratos entre a interface (Desktop) e o motor de aquisição (Runtime).
// Na etapa 1 o Runtime roda no mesmo processo da interface; na etapa 2 ele passa para o
// CodeControl.Service e estes mesmos contratos trafegam por Named Pipes. Por isso são só
// records imutáveis (fáceis de serializar) e uma interface assíncrona.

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
    string? LastError)
{
    public double SuccessRate => TotalReads + TotalErrors == 0 ? 0 : 100.0 * TotalReads / (TotalReads + TotalErrors);
}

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

    event EventHandler<AcquisitionStateChangedEventArgs>? StateChanged;

    Task StartAsync(CancellationToken ct = default);

    Task PauseAsync(CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);

    /// <summary>Recarrega o cadastro (dispositivos e variáveis) sem parar os demais dispositivos.</summary>
    Task ReloadConfigurationAsync(CancellationToken ct = default);

    IReadOnlyList<VariableSnapshot> GetVariableSnapshots();

    IReadOnlyList<DeviceRuntimeStatus> GetDeviceStatuses();

    RuntimeStatistics GetStatistics();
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
