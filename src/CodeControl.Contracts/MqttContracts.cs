namespace CodeControl.Contracts;

// Contratos de MQTT entre a interface e o motor (etapa 4). O broker interno, as conexões externas,
// o explorer e as republicações rodam no motor (serviço ou modo integrado): a interface só consulta e pede.

public sealed record MqttErrorEntry(DateTimeOffset Timestamp, string Message);

public sealed record MqttBrokerStatus(
    bool Enabled,
    bool Running,
    string ListenAddress,
    int Port,
    bool PlainPortEnabled,
    bool TlsEnabled,
    int TlsPort,
    bool AllowAnonymous,
    int UserCount,
    int ConnectedClients,
    int MaxConnections,
    double MessagesInPerSecond,
    double MessagesOutPerSecond,
    long MessagesIn,
    long MessagesOut,
    long BytesIn,
    long BytesOut,
    long RejectedConnections,
    long DroppedMessages,
    int TopicCount,
    DateTimeOffset? StartedAt,
    IReadOnlyList<MqttErrorEntry> RecentErrors)
{
    public static MqttBrokerStatus Unavailable(string reason) =>
        new(false, false, string.Empty, 0, false, false, 0, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, [new MqttErrorEntry(DateTimeOffset.UtcNow, reason)]);
}

public sealed record MqttBrokerClient(
    string ClientId,
    string? RemoteAddress,
    string? UserName,
    string ProtocolVersion,
    DateTimeOffset ConnectedAt,
    DateTimeOffset LastActivity,
    long MessagesReceived,
    long MessagesSent,
    long BytesReceived,
    long BytesSent);

/// <summary>Estado de uma conexão com broker externo (compartilhada por dispositivos e republicações).</summary>
public sealed record MqttConnectionStatus(
    Guid ConnectionId,
    string Name,
    string Endpoint,
    bool Connected,
    int Users,
    long MessagesIn,
    long MessagesOut,
    DateTimeOffset? ConnectedSince,
    int ReconnectAttempts,
    string? LastError);

public sealed record MqttPublicationStatus(
    Guid PublicationId,
    string Name,
    bool Active,
    long Published,
    long Failed,
    long Skipped,
    DateTimeOffset? LastPublished,
    string? LastError,
    long Buffered = 0);

public sealed record MqttExplorerTopic(
    string Topic,
    long MessageCount,
    DateTimeOffset LastReceived,
    int LastSize,
    int Qos,
    bool Retained,
    string Preview);

public sealed record MqttExplorerMessage(
    string Topic,
    string Payload,
    bool IsBinary,
    bool Truncated,
    int Size,
    int Qos,
    bool Retain,
    DateTimeOffset ReceivedAt,
    string? Origin);

/// <param name="Active">O explorer está recebendo mensagens desta fonte.</param>
public sealed record MqttExplorerSnapshot(
    Guid? ConnectionId,
    bool Active,
    string? Error,
    int TotalTopics,
    long TotalMessages,
    IReadOnlyList<MqttExplorerTopic> Topics);

/// <param name="ConnectionId">Nulo = broker interno.</param>
public sealed record MqttPublishRequest(Guid? ConnectionId, string Topic, string Payload, int Qos, bool Retain);

public sealed record MqttOperationResult(bool Success, string Message);

/// <summary>Operações de MQTT que a interface pede ao motor.</summary>
public interface IMqttRuntime
{
    Task<MqttBrokerStatus> GetBrokerStatusAsync(CancellationToken ct = default);

    Task<IReadOnlyList<MqttBrokerClient>> GetBrokerClientsAsync(CancellationToken ct = default);

    /// <summary>Desconecta um cliente do broker interno. Permissão e auditoria ficam na camada Application.</summary>
    Task<MqttOperationResult> DisconnectClientAsync(string clientId, string user, CancellationToken ct = default);

    Task<IReadOnlyList<MqttConnectionStatus>> GetConnectionStatusesAsync(CancellationToken ct = default);

    Task<IReadOnlyList<MqttPublicationStatus>> GetPublicationStatusesAsync(CancellationToken ct = default);

    /// <summary>
    /// Tópicos vistos pelo explorer numa fonte (nulo = broker interno). Para brokers externos, a primeira
    /// consulta ativa a assinatura "#" na conexão; ela é desligada após alguns minutos sem consultas.
    /// </summary>
    Task<MqttExplorerSnapshot> GetExplorerTopicsAsync(Guid? connectionId, string? search, int max, CancellationToken ct = default);

    /// <summary>Histórico recente (limitado) de um tópico, da mensagem mais nova para a mais antiga.</summary>
    Task<IReadOnlyList<MqttExplorerMessage>> GetExplorerHistoryAsync(Guid? connectionId, string topic, CancellationToken ct = default);

    /// <summary>Publicação manual. Permissão e auditoria ficam na camada Application.</summary>
    Task<MqttOperationResult> PublishAsync(MqttPublishRequest request, string user, CancellationToken ct = default);

    /// <summary>Conecta a um broker externo cadastrado, sem afetar a conexão em uso, e desconecta.</summary>
    Task<MqttOperationResult> TestConnectionAsync(Guid connectionId, CancellationToken ct = default);
}
