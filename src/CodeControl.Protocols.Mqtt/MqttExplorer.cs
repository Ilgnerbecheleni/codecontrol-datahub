using CodeControl.Contracts;

namespace CodeControl.Protocols.Mqtt;

/// <summary>
/// MQTT Explorer (seção 11). No broker interno, o próprio broker registra tudo o que passa. Numa conexão
/// externa, o explorer assina "#" sob demanda (quando a tela consulta) e solta a assinatura depois de alguns
/// minutos sem consultas, para não manter tráfego à toa.
/// </summary>
internal sealed class MqttExplorer(MqttConnectionHub hub) : IAsyncDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(3);

    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<MqttExplorerSnapshot> GetTopicsAsync(Guid? connectionId, string? search, int max, CancellationToken ct)
    {
        if (connectionId is null)
        {
            var broker = hub.Broker;
            var store = broker.Explorer;
            return new MqttExplorerSnapshot(null, broker.IsConnected,
                broker.IsConnected ? null : broker.Settings.Enabled ? broker.LastError ?? "Broker interno parado." : "O broker interno está desligado.",
                store.Count, store.TotalMessages, store.Topics(search, max));
        }

        var session = await GetSessionAsync(connectionId.Value, ct).ConfigureAwait(false);
        var endpoint = session.Lease?.Endpoint;
        return new MqttExplorerSnapshot(connectionId, endpoint?.IsConnected == true,
            session.Error ?? (endpoint is { IsConnected: false } ? endpoint.LastError ?? "Conectando…" : null),
            session.Store.Count, session.Store.TotalMessages, session.Store.Topics(search, max));
    }

    public async Task<IReadOnlyList<MqttExplorerMessage>> GetHistoryAsync(Guid? connectionId, string topic, CancellationToken ct)
    {
        if (connectionId is null)
        {
            return hub.Broker.Explorer.History(topic);
        }

        var session = await GetSessionAsync(connectionId.Value, ct).ConfigureAwait(false);
        return session.Store.History(topic);
    }

    /// <summary>Fecha sessões ociosas. Chamado periodicamente pelo serviço MQTT.</summary>
    public async Task SweepAsync(DateTimeOffset now)
    {
        List<Session> idle;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            idle = [.. _sessions.Values.Where(s => now - s.LastAccess > IdleTimeout)];
            foreach (var session in idle)
            {
                _sessions.Remove(session.ConnectionId);
            }
        }
        finally
        {
            _gate.Release();
        }

        foreach (var session in idle)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await SweepAsync(DateTimeOffset.MaxValue).ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task<Session> GetSessionAsync(Guid connectionId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_sessions.TryGetValue(connectionId, out var session))
            {
                session = new Session(connectionId);
                try
                {
                    session.Lease = await hub.AcquireAsync(connectionId, ct).ConfigureAwait(false);
                    session.Subscription = session.Lease.Endpoint.Subscribe("#", 0, session.Store.Record);
                }
                catch (InvalidOperationException ex)
                {
                    // Não guarda a sessão com erro: a próxima consulta tenta de novo (ex.: conexão reabilitada).
                    session.Error = ex.Message;
                    return session;
                }

                _sessions[connectionId] = session;
            }

            session.LastAccess = DateTimeOffset.UtcNow;
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class Session(Guid connectionId) : IAsyncDisposable
    {
        public Guid ConnectionId { get; } = connectionId;

        public MqttTopicStore Store { get; } = new();

        public MqttEndpointLease? Lease { get; set; }

        public IDisposable? Subscription { get; set; }

        public string? Error { get; set; }

        public DateTimeOffset LastAccess { get; set; } = DateTimeOffset.UtcNow;

        public async ValueTask DisposeAsync()
        {
            Subscription?.Dispose();
            if (Lease is not null)
            {
                await Lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
