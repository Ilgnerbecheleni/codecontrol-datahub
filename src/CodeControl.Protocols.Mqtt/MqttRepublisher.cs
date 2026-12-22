using System.Text;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Buffering;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.Logging;

namespace CodeControl.Protocols.Mqtt;

/// <summary>
/// Gateway MQTT (seção 26): publica variáveis adquiridas (de qualquer protocolo) num broker, por intervalo,
/// por mudança ou ambos, em texto simples, JSON, template ou JSON agrupado.
/// <para>Proteção contra loops, em duas camadas:</para>
/// <list type="number">
/// <item>Ao carregar: uma variável MQTT não é republicada num tópico que ela mesma assina no mesmo broker.</item>
/// <item>Em execução (MQTT 5): cada mensagem leva <c>x-codecontrol-hops</c>; acima de <see cref="MqttPublication.MaxHops"/>
/// saltos entre DataHubs, a republicação é bloqueada.</item>
/// </list>
/// </summary>
internal sealed partial class MqttRepublisher(
    MqttConnectionHub hub,
    IMqttPublicationRepository publications,
    IDeviceRepository devices,
    IVariableRepository variables,
    AcquisitionEngine engine,
    MqttHopRegistry hops,
    TimeProvider clock,
    ILogger<MqttRepublisher> logger,
    IOfflineBuffer? buffer = null) : IAsyncDisposable
{
    /// <summary>Capacidade do buffer offline por republicação (descarta as mais antigas, contando).</summary>
    public const long BufferCapacity = 100_000;
    private const int DrainPerTick = 200;

    /// <summary>Identifica este DataHub nas mensagens que ele publica (propriedade MQTT 5).</summary>
    public static readonly string InstanceId = $"{Environment.MachineName}/{Guid.NewGuid().ToString("N")[..8]}";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<ActivePublication> _active = [];

    public async Task ReloadAsync(CancellationToken ct)
    {
        var allPublications = await publications.ListAsync(ct).ConfigureAwait(false);
        var deviceList = await devices.ListAsync(ct).ConfigureAwait(false);
        var variableList = await variables.ListAsync(ct).ConfigureAwait(false);
        var devicesById = deviceList.ToDictionary(d => d.Id);
        var variablesById = variableList.ToDictionary(v => v.Id);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = _active.ToDictionary(a => a.Publication.Id);
            var next = new List<ActivePublication>();
            foreach (var publication in allPublications.Where(p => p.Enabled))
            {
                var items = new List<PublishedVariable>();
                var problems = new List<string>();
                foreach (var id in publication.VariableIds)
                {
                    if (!variablesById.TryGetValue(id, out var variable) || !devicesById.TryGetValue(variable.DeviceId, out var device))
                    {
                        problems.Add("uma variável selecionada foi excluída");
                        continue;
                    }

                    var topic = PublicationTopic.Render(publication.TopicTemplate, device.Name, variable.Name, variable.Group ?? device.Group);
                    if (MqttLoopGuard.LoopsBack(publication.ConnectionId, device, variable, topic))
                    {
                        problems.Add($"'{device.Name}.{variable.Name}' assina '{variable.Address}' no mesmo broker de destino ({topic}): republicar criaria um loop");
                        continue;
                    }

                    items.Add(new PublishedVariable(variable, device, topic));
                }

                previous.Remove(publication.Id, out var old);
                var active = new ActivePublication(publication, items, old?.Stats ?? new PublicationStats());
                active.Stats.ConfigurationProblem = problems.Count == 0 ? null : $"Ignorada(s): {string.Join("; ", problems)}.";
                if (active.Stats.ConfigurationProblem is { } problem)
                {
                    LogConfigurationProblem(logger, publication.Name, problem);
                }

                try
                {
                    active.Lease = await hub.AcquireAsync(publication.ConnectionId, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    active.Stats.LastError = ex.Message;
                }

                if (old?.Lease is { } oldLease)
                {
                    await oldLease.DisposeAsync().ConfigureAwait(false);
                }

                next.Add(active);
            }

            foreach (var removed in previous.Values)
            {
                if (removed.Lease is { } lease)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }

            _active = next;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<MqttPublicationStatus> GetStatuses(IReadOnlyList<MqttPublication> all)
    {
        var active = Volatile.Read(ref _active).ToDictionary(a => a.Publication.Id);
        return all.Select(p => active.TryGetValue(p.Id, out var a)
                ? new MqttPublicationStatus(p.Id, p.Name, a.Lease?.Endpoint.IsConnected == true && engine.State == AcquisitionState.Running,
                    a.Stats.Published, a.Stats.Failed, a.Stats.Skipped, a.Stats.LastPublished,
                    a.Stats.LastError ?? a.Stats.ConfigurationProblem, buffer?.Count(BufferKey(p.Id)) ?? 0)
                : new MqttPublicationStatus(p.Id, p.Name, false, 0, 0, 0, null, p.Enabled ? "Aguardando recarga do cadastro." : "Desabilitada."))
            .ToList();
    }

    /// <summary>Laço de publicação: verifica o que está devido a cada 100 ms.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100), clock);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (engine.State != AcquisitionState.Running)
            {
                continue;
            }

            var snapshots = engine.GetVariableSnapshots().ToDictionary(s => s.VariableId);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var active in _active)
                {
                    await TickAsync(active, snapshots, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var active in _active)
            {
                if (active.Lease is { } lease)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }

            _active = [];
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    private async Task TickAsync(ActivePublication active, Dictionary<Guid, VariableSnapshot> snapshots, CancellationToken ct)
    {
        var endpoint = active.Lease?.Endpoint;
        if (endpoint is null || active.Items.Count == 0)
        {
            return;
        }

        var p = active.Publication;
        if (buffer is not null && endpoint.IsConnected && buffer.Count(BufferKey(p.Id)) > 0 && !await DrainAsync(active, endpoint, ct).ConfigureAwait(false))
        {
            return; // ainda esvaziando o buffer: mantém a ordem das mensagens
        }

        var now = clock.GetUtcNow();
        if (p.IsGrouped)
        {
            var values = active.Items.Select(i => (Item: i, Snapshot: snapshots.GetValueOrDefault(i.Variable.Id))).ToList();
            var usable = values.Where(v => Usable(p, v.Snapshot)).ToList();
            if (usable.Count == 0)
            {
                return;
            }

            var changed = usable.Any(v => v.Item.State.HasChanged(v.Snapshot!));
            if (!IsDue(p, active.GroupState, changed, now))
            {
                return;
            }

            var maxHops = usable.Max(v => hops.Get(v.Item.Variable.Id));
            var payload = PublicationPayload.ForGroup([.. usable.Select(v => ToValue(v.Item, v.Snapshot!))], now);
            if (await PublishAsync(active, endpoint, active.Items[0].Topic, payload, maxHops + 1, ct).ConfigureAwait(false))
            {
                active.GroupState.PublishedAt = now;
                foreach (var (item, snapshot) in usable)
                {
                    item.State.Remember(snapshot!);
                }
            }

            return;
        }

        foreach (var item in active.Items)
        {
            var snapshot = snapshots.GetValueOrDefault(item.Variable.Id);
            if (!Usable(p, snapshot) || !IsDue(p, item.State, item.State.HasChanged(snapshot!), now))
            {
                continue;
            }

            var value = ToValue(item, snapshot!);
            var payload = p.Format switch
            {
                PublicationPayloadFormat.Value => PublicationPayload.ForValue(value),
                PublicationPayloadFormat.Template => PublicationPayload.ForTemplate(p.Template ?? string.Empty, value),
                _ => PublicationPayload.ForJson(value),
            };
            if (await PublishAsync(active, endpoint, item.Topic, payload, hops.Get(item.Variable.Id) + 1, ct).ConfigureAwait(false))
            {
                item.State.PublishedAt = now;
                item.State.Remember(snapshot!);
            }
        }
    }

    private async Task<bool> PublishAsync(ActivePublication active, IMqttEndpoint endpoint, string topic, string payload, int hopCount, CancellationToken ct)
    {
        var stats = active.Stats;
        if (hopCount > MqttPublication.MaxHops)
        {
            stats.Skipped++;
            stats.LastError = $"Loop bloqueado: a mensagem já passou por {hopCount - 1} DataHub(s) (limite {MqttPublication.MaxHops}).";
            return false;
        }

        if (!endpoint.IsConnected)
        {
            stats.LastError = $"{endpoint.Name} desconectado. {endpoint.LastError}".Trim();
            if (buffer is not null && active.Publication.BufferOffline)
            {
                // Store and forward: guarda com o horário original (já no payload) e reenvia na volta do broker.
                var entry = new BufferEntry("mqtt", Guid.CreateVersion7(), clock.GetUtcNow(),
                    System.Text.Json.JsonSerializer.Serialize(new BufferedMessage(topic, payload, active.Publication.Qos, active.Publication.Retain, hopCount)));
                var result = buffer.Enqueue(BufferKey(active.Publication.Id), [entry], new BufferLimits(BufferCapacity, DiscardOldest: true));
                stats.Skipped += result.Discarded;
                return result.Accepted > 0;
            }

            stats.Skipped++;
            return false;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var message = new MqttOutboundMessage(topic, Encoding.UTF8.GetBytes(payload), active.Publication.Qos, active.Publication.Retain, hopCount, InstanceId);
            await endpoint.PublishAsync(message, timeout.Token).ConfigureAwait(false);
            stats.Published++;
            stats.LastPublished = clock.GetUtcNow();
            stats.LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            stats.Failed++;
            var first = stats.LastError is null;
            stats.LastError = ex is OperationCanceledException ? "Sem confirmação do broker em 5 s." : ex.Message;
            if (first)
            {
                LogPublishFailed(logger, active.Publication.Name, topic, stats.LastError);
            }

            return false;
        }
    }

    public static string BufferKey(Guid publicationId) => $"mqtt:{publicationId:D}";

    /// <summary>Reenvia o buffer em ordem. Só remove cada mensagem depois que o broker confirmou a publicação.</summary>
    private async Task<bool> DrainAsync(ActivePublication active, IMqttEndpoint endpoint, CancellationToken ct)
    {
        var key = BufferKey(active.Publication.Id);
        var items = buffer!.Peek(key, DrainPerTick);
        var sent = new List<long>();
        try
        {
            foreach (var item in items)
            {
                var message = System.Text.Json.JsonSerializer.Deserialize<BufferedMessage>(item.Payload)!;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await endpoint.PublishAsync(new MqttOutboundMessage(message.Topic, Encoding.UTF8.GetBytes(message.Payload), message.Qos, message.Retain, message.Hops, InstanceId), timeout.Token).ConfigureAwait(false);
                sent.Add(item.Sequence);
                active.Stats.Published++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            active.Stats.Failed++;
            active.Stats.LastError = $"Reenvio do buffer offline interrompido: {(ex is OperationCanceledException ? "sem confirmação do broker em 5 s" : ex.Message)}";
        }
        finally
        {
            buffer.Remove(key, sent);
        }

        return buffer.Count(key) == 0;
    }

    private sealed record BufferedMessage(string Topic, string Payload, int Qos, bool Retain, int Hops);

    private static bool Usable(MqttPublication p, VariableSnapshot? s) =>
        s is not null && s.Quality is not (DataQuality.Waiting or DataQuality.Disabled) && s.Value.HasValue && (p.PublishBadQuality || s.Quality == DataQuality.Good);

    private static bool IsDue(MqttPublication p, PublishState state, bool changed, DateTimeOffset now)
    {
        var elapsed = state.PublishedAt is { } at ? (now - at).TotalMilliseconds : double.MaxValue;
        return p.Trigger switch
        {
            PublicationTrigger.Interval => elapsed >= p.IntervalMs,
            PublicationTrigger.OnChange => changed && elapsed >= p.IntervalMs,
            _ => elapsed >= p.IntervalMs || (changed && elapsed >= 100),
        };
    }

    private static PublicationValue ToValue(PublishedVariable item, VariableSnapshot s) =>
        new(item.Device.Name, item.Variable.Name, item.Variable.Group, item.Variable.Unit, s.Value, s.Quality, s.Timestamp, s.RawValue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Republicação '{Name}': falha ao publicar em '{Topic}': {Reason}")]
    private static partial void LogPublishFailed(ILogger logger, string name, string topic, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Republicação '{Name}': {Problem}")]
    private static partial void LogConfigurationProblem(ILogger logger, string name, string problem);

    private sealed class PublicationStats
    {
        public long Published { get; set; }

        public long Failed { get; set; }

        public long Skipped { get; set; }

        public DateTimeOffset? LastPublished { get; set; }

        public string? LastError { get; set; }

        public string? ConfigurationProblem { get; set; }
    }

    private class PublishState
    {
        private VariableValue _value;
        private DataQuality _quality = DataQuality.Waiting;
        private bool _known;

        public DateTimeOffset? PublishedAt { get; set; }

        public bool HasChanged(VariableSnapshot s) => !_known || s.Quality != _quality || !s.Value.Equals(_value);

        public void Remember(VariableSnapshot s)
        {
            _value = s.Value;
            _quality = s.Quality;
            _known = true;
        }
    }

    private sealed record PublishedVariable(Variable Variable, Device Device, string Topic)
    {
        public PublishState State { get; } = new();
    }

    private sealed class ActivePublication(MqttPublication publication, List<PublishedVariable> items, PublicationStats stats)
    {
        public MqttPublication Publication { get; } = publication;

        public List<PublishedVariable> Items { get; } = items;

        public PublicationStats Stats { get; } = stats;

        public PublishState GroupState { get; } = new();

        public MqttEndpointLease? Lease { get; set; }
    }
}
