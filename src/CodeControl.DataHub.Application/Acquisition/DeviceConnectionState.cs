using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>Fotografia do estado de conexão de um device, exposta pela API de status.</summary>
public sealed record DeviceConnectionState(
    Guid DeviceId,
    string DeviceName,
    ProtocolType Protocol,
    ConnectorStatus Status,
    int ReconnectAttempts,
    string? LastError,
    DateTimeOffset? ConnectedSince,
    DateTimeOffset? LastGoodReadAt);
