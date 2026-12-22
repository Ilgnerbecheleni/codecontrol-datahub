using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;

namespace CodeControl.Infrastructure.Ipc;

/// <summary><see cref="IMqttRuntime"/> atendido pelo serviço do Windows, pelo mesmo pipe do motor.</summary>
public sealed class PipeMqttRuntime(PipeRuntimeClient client) : IMqttRuntime
{
    public async Task<MqttBrokerStatus> GetBrokerStatusAsync(CancellationToken ct = default) =>
        (await client.SendMqttAsync(new MqttRequest(MqttOperation.BrokerStatus), ct).ConfigureAwait(false)).Broker
        ?? throw new InvalidDataException("Resposta sem estado do broker.");

    public async Task<IReadOnlyList<MqttBrokerClient>> GetBrokerClientsAsync(CancellationToken ct = default) =>
        (await client.SendMqttAsync(new MqttRequest(MqttOperation.BrokerClients), ct).ConfigureAwait(false)).Clients ?? [];

    public async Task<MqttOperationResult> DisconnectClientAsync(string clientId, string user, CancellationToken ct = default) =>
        Result(await client.SendMqttAsync(new MqttRequest(MqttOperation.DisconnectClient, ClientId: clientId), ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<MqttConnectionStatus>> GetConnectionStatusesAsync(CancellationToken ct = default) =>
        (await client.SendMqttAsync(new MqttRequest(MqttOperation.ConnectionStatuses), ct).ConfigureAwait(false)).Connections ?? [];

    public async Task<IReadOnlyList<MqttPublicationStatus>> GetPublicationStatusesAsync(CancellationToken ct = default) =>
        (await client.SendMqttAsync(new MqttRequest(MqttOperation.PublicationStatuses), ct).ConfigureAwait(false)).Publications ?? [];

    public async Task<MqttExplorerSnapshot> GetExplorerTopicsAsync(Guid? connectionId, string? search, int max, CancellationToken ct = default) =>
        (await client.SendMqttAsync(new MqttRequest(MqttOperation.ExplorerTopics, connectionId, Search: search, Max: max), ct).ConfigureAwait(false)).Explorer
        ?? throw new InvalidDataException("Resposta sem dados do explorer.");

    public async Task<IReadOnlyList<MqttExplorerMessage>> GetExplorerHistoryAsync(Guid? connectionId, string topic, CancellationToken ct = default) =>
        (await client.SendMqttAsync(new MqttRequest(MqttOperation.ExplorerHistory, connectionId, Topic: topic), ct).ConfigureAwait(false)).History ?? [];

    public async Task<MqttOperationResult> PublishAsync(MqttPublishRequest request, string user, CancellationToken ct = default) =>
        Result(await client.SendMqttAsync(new MqttRequest(MqttOperation.Publish, request?.ConnectionId, Publish: request), ct).ConfigureAwait(false));

    public async Task<MqttOperationResult> TestConnectionAsync(Guid connectionId, CancellationToken ct = default) =>
        Result(await client.SendMqttAsync(new MqttRequest(MqttOperation.TestConnection, connectionId), ct).ConfigureAwait(false));

    private static MqttOperationResult Result(MqttResponse response) =>
        response.Result ?? throw new InvalidDataException("Resposta sem resultado.");
}
