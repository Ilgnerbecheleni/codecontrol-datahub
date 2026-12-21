using CodeControl.Core.Values;

namespace CodeControl.Runtime.Engine;

/// <summary>Amostra que trafega na fila (Channel) do driver até o processador.</summary>
public readonly record struct AcquiredSample(
    Guid VariableId,
    Guid DeviceId,
    VariableValue Value,
    double? Raw,
    DataQuality Quality,
    DateTimeOffset Timestamp,
    string? Error);
