using System.Collections.Concurrent;
using System.Text;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.Logging;

namespace CodeControl.Protocols.Mqtt;

/// <summary>Saltos (hops) da última mensagem recebida por variável, usados pela republicação contra loops.</summary>
public sealed class MqttHopRegistry
{
    private readonly ConcurrentDictionary<Guid, int> _hops = new();

    public void Set(Guid variableId, int hops) => _hops[variableId] = hops;

    public int Get(Guid variableId) => _hops.TryGetValue(variableId, out var hops) ? hops : 0;
}

public sealed class MqttDriverProvider(MqttConnectionHub hub, MqttHopRegistry hops, TimeProvider clock, ILoggerFactory loggerFactory) : IProtocolDriverProvider
{
    public ProtocolType Protocol => ProtocolType.Mqtt;

    public IProtocolDriver Create(Device device) => new MqttDriver(device, hub, hops, clock, loggerFactory.CreateLogger<MqttDriver>());
}

/// <summary>
/// Driver MQTT (seção 13). Não faz polling: assina os tópicos das variáveis e guarda o último resultado de
/// cada uma; o motor recolhe o que chegou a cada ciclo (<see cref="IProtocolDriver.ReportsOnlyChanges"/>).
/// Cada mensagem é interpretada uma única vez (um <see cref="MqttPayload"/>) e distribuída para todas as
/// variáveis daquele tópico — várias variáveis podem ler campos JSON diferentes do mesmo payload.
/// </summary>
internal sealed partial class MqttDriver(Device device, MqttConnectionHub hub, MqttHopRegistry hops, TimeProvider clock, ILogger logger)
    : IProtocolDriver, ITrafficReporter
{
    private readonly MqttDeviceSettings _settings = MqttDeviceSettings.Read(device.ConnectionSettingsJson);
    private readonly Dictionary<string, TopicBinding> _bindings = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _bound = [];
    private readonly ConcurrentDictionary<Guid, DriverReadResult> _pending = new();
    private readonly Lock _lock = new();
    private MqttEndpointLease? _lease;
    private long _messages;
    private long _bytesIn;
    private long _bytesOut;
    private long _payloadErrors;
    private long _discarded;
    private long _published;
    private long _subscribed;
    private string? _lastProblem;

    public bool IsConnected => _lease?.Endpoint.IsConnected == true;

    public bool ReportsOnlyChanges => true;

    public DeviceTraffic Traffic
    {
        get
        {
            // Conta só assinaturas já feitas no broker (não as apenas registradas), para o número refletir o estado real.
            return new DeviceTraffic(
                Interlocked.Read(ref _subscribed) + Interlocked.Read(ref _published),
                Interlocked.Read(ref _messages),
                Interlocked.Read(ref _discarded),
                Interlocked.Read(ref _payloadErrors),
                Interlocked.Read(ref _bytesOut),
                Interlocked.Read(ref _bytesIn),
                Volatile.Read(ref _lastProblem));
        }
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        _lease ??= await hub.AcquireAsync(_settings.ConnectionId, ct).ConfigureAwait(false);
        await _lease.Endpoint.WaitConnectedAsync(ct).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            foreach (var binding in _bindings.Values)
            {
                binding.Subscription?.Dispose();
            }

            _bindings.Clear();
            _bound.Clear();
            Interlocked.Exchange(ref _subscribed, 0);
        }

        _pending.Clear();
        if (_lease is { } lease)
        {
            _lease = null;
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var endpoint = _lease?.Endpoint ?? throw new InvalidOperationException("Driver MQTT não conectado.");
        if (!endpoint.IsConnected)
        {
            throw new InvalidOperationException($"Conexão com {endpoint.Name} perdida. {endpoint.LastError}".Trim());
        }

        EnsureSubscriptions(endpoint, variables);
        var results = new List<DriverReadResult>();
        foreach (var variable in variables)
        {
            if (_pending.TryRemove(variable.Id, out var result))
            {
                results.Add(result);
            }
        }

        return Task.FromResult<IReadOnlyList<DriverReadResult>>(results);
    }

    /// <summary>
    /// Escrita = publicação no tópico de escrita da variável (seção 25). Com QoS 1/2 a confirmação do broker é a
    /// "verificação de retorno"; nada é reenviado automaticamente depois de uma reconexão.
    /// </summary>
    public async Task WriteAsync(Variable variable, VariableValue rawValue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variable);
        var endpoint = _lease?.Endpoint ?? throw new InvalidOperationException("Driver MQTT não conectado.");
        var settings = MqttVariableSettings.Read(variable.ProtocolSettingsJson);
        var topic = settings.EffectiveWriteTopic(variable.Address?.Trim())
                    ?? throw new InvalidOperationException("A variável não tem tópico de escrita (sem curingas).");
        var payload = Encoding.UTF8.GetBytes(PublicationPayload.ValueText(rawValue));
        await endpoint.PublishAsync(new MqttOutboundMessage(topic, payload, _settings.Qos, settings.WriteRetain), ct).ConfigureAwait(false);
        Interlocked.Increment(ref _published);
        Interlocked.Add(ref _bytesOut, payload.Length);
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync(CancellationToken.None));

    private void EnsureSubscriptions(IMqttEndpoint endpoint, IReadOnlyList<Variable> variables)
    {
        List<TopicBinding> created = [];
        lock (_lock)
        {
            foreach (var variable in variables)
            {
                if (!_bound.Add(variable.Id))
                {
                    continue;
                }

                var topic = variable.Address?.Trim() ?? string.Empty;
                if (MqttTopic.ValidateFilter(topic) is { } error)
                {
                    _pending[variable.Id] = DriverReadResult.Failed(variable.Id, error);
                    continue;
                }

                MqttVariableSettings settings;
                try
                {
                    settings = MqttVariableSettings.Read(variable.ProtocolSettingsJson);
                }
                catch (System.Text.Json.JsonException)
                {
                    _pending[variable.Id] = DriverReadResult.Failed(variable.Id, "Configuração MQTT da variável corrompida.");
                    continue;
                }

                if (!_bindings.TryGetValue(topic, out var binding))
                {
                    binding = new TopicBinding(topic);
                    _bindings[topic] = binding;
                    created.Add(binding);
                }

                binding.Add(new VariableBinding(variable, settings));
            }
        }

        // Assina depois de montar a lista completa: mensagens retidas chegam já para todas as variáveis do tópico.
        foreach (var binding in created)
        {
            binding.Subscription = endpoint.Subscribe(binding.Topic, _settings.Qos, message => OnMessage(binding, message));
            Interlocked.Increment(ref _subscribed);
        }
    }

    private void OnMessage(TopicBinding binding, MqttInboundMessage message)
    {
        Interlocked.Increment(ref _messages);
        Interlocked.Add(ref _bytesIn, message.Payload.Length);
        var now = clock.GetUtcNow();
        using var payload = MqttPayload.Parse(message.Payload);
        foreach (var vb in binding.Variables)
        {
            var extraction = MqttPayloadDecoder.Extract(payload, vb.Settings, vb.Variable.DataType);
            if (extraction.Missing && vb.Settings.IgnoreMissingField)
            {
                continue;
            }

            if (extraction.SourceTimestamp is { } source)
            {
                if (vb.Settings.MaxMessageAgeMs is { } maxAge && (now - source).TotalMilliseconds > maxAge)
                {
                    Discard($"{vb.Variable.Name}: mensagem de {source:HH:mm:ss} descartada (mais antiga que {maxAge} ms).");
                    continue;
                }

                if (vb.LastSource is { } last && source < last)
                {
                    Discard($"{vb.Variable.Name}: mensagem fora de ordem descartada ({source:HH:mm:ss.fff} < {last:HH:mm:ss.fff}).");
                    continue;
                }

                vb.LastSource = source;
            }

            if (extraction.Success)
            {
                _pending[vb.Variable.Id] = new DriverReadResult(vb.Variable.Id, extraction.Value, DataQuality.Good, extraction.SourceTimestamp);
            }
            else
            {
                Interlocked.Increment(ref _payloadErrors);
                var problem = $"{vb.Variable.Name} ({message.Topic}): {extraction.Error}";
                Volatile.Write(ref _lastProblem, problem);
                _pending[vb.Variable.Id] = DriverReadResult.Failed(vb.Variable.Id, extraction.Error!);
                LogPayloadProblem(logger, device.Name, problem);
            }

            hops.Set(vb.Variable.Id, message.Hops);
        }
    }

    private void Discard(string reason)
    {
        Interlocked.Increment(ref _discarded);
        Volatile.Write(ref _lastProblem, reason);
        LogDiscarded(logger, device.Name, reason);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "MQTT '{DeviceName}': {Problem}")]
    private static partial void LogPayloadProblem(ILogger logger, string deviceName, string problem);

    [LoggerMessage(Level = LogLevel.Debug, Message = "MQTT '{DeviceName}': {Reason}")]
    private static partial void LogDiscarded(ILogger logger, string deviceName, string reason);

    private sealed class TopicBinding(string topic)
    {
        private VariableBinding[] _variables = [];

        public string Topic { get; } = topic;

        public IDisposable? Subscription { get; set; }

        public IReadOnlyList<VariableBinding> Variables => Volatile.Read(ref _variables);

        public void Add(VariableBinding binding) => _variables = [.. _variables, binding];
    }

    private sealed class VariableBinding(Variable variable, MqttVariableSettings settings)
    {
        public Variable Variable { get; } = variable;

        public MqttVariableSettings Settings { get; } = settings;

        public DateTimeOffset? LastSource { get; set; }
    }
}
