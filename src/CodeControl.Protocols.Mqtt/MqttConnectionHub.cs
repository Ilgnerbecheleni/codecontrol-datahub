using System.Diagnostics;
using System.Text.Json;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Mqtt;
using Microsoft.Extensions.Logging;
using MQTTnet;

namespace CodeControl.Protocols.Mqtt;

/// <summary>Uso de um endpoint. Ao descartar, a conexão externa é fechada se ninguém mais a usar.</summary>
public sealed class MqttEndpointLease : IAsyncDisposable
{
    private readonly Func<ValueTask>? _release;
    private int _released;

    internal MqttEndpointLease(IMqttEndpoint endpoint, Func<ValueTask>? release)
    {
        Endpoint = endpoint;
        _release = release;
    }

    public IMqttEndpoint Endpoint { get; }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _released, 1) == 0 && _release is not null ? _release() : ValueTask.CompletedTask;
}

/// <summary>
/// Gerencia as conexões MQTT do motor: o broker interno e uma única conexão por broker externo cadastrado,
/// compartilhada por contagem de referências (seção 12: não criar uma conexão por variável).
/// </summary>
public sealed class MqttConnectionHub(
    MqttBrokerHost broker,
    IMqttConnectionRepository connections,
    ISecretProtector secrets,
    ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;
    private readonly Dictionary<Guid, Holder> _external = [];

    public MqttBrokerHost Broker => broker;

    public async Task<MqttEndpointLease> AcquireAsync(Guid? connectionId, CancellationToken ct = default)
    {
        if (connectionId is not { } id)
        {
            return new MqttEndpointLease(broker, null);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_external.TryGetValue(id, out var holder))
            {
                var config = await connections.GetAsync(id, ct).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("A conexão MQTT escolhida não existe mais. Edite o dispositivo ou a republicação.");
                if (!config.Enabled)
                {
                    throw new InvalidOperationException($"A conexão MQTT '{config.Name}' está desabilitada.");
                }

                var endpoint = new ExternalBrokerEndpoint(config, secrets, loggerFactory.CreateLogger<ExternalBrokerEndpoint>());
                endpoint.Start(Fingerprint(config));
                holder = new Holder(endpoint);
                _external[id] = holder;
            }

            holder.References++;
            return new MqttEndpointLease(holder.Endpoint, () => ReleaseAsync(id));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Relê o cadastro: conexões editadas reconectam com os novos parâmetros; removidas ficam indisponíveis.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var (id, holder) in _external)
            {
                var config = await connections.GetAsync(id, ct).ConfigureAwait(false);
                if (config is null)
                {
                    await holder.Endpoint.ReconfigureAsync(new MqttConnection { Id = id, Name = holder.Endpoint.Name, Host = "-", Enabled = false }, "removed").ConfigureAwait(false);
                    continue;
                }

                var fingerprint = Fingerprint(config);
                if (fingerprint != holder.Endpoint.Fingerprint)
                {
                    await holder.Endpoint.ReconfigureAsync(config, fingerprint).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MqttConnectionStatus>> GetStatusesAsync(CancellationToken ct = default)
    {
        var all = await connections.ListAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return all.Select(c => _external.TryGetValue(c.Id, out var h)
                    ? h.Endpoint.GetStatus(h.References)
                    : new MqttConnectionStatus(c.Id, c.Name, c.Endpoint, false, 0, 0, 0, null, 0, c.Enabled ? "Sem uso: nenhum dispositivo ou republicação ativa usa esta conexão." : "Desabilitada."))
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>"Testar conexão": cliente temporário, sem afetar a conexão em uso.</summary>
    public async Task<MqttOperationResult> TestAsync(Guid connectionId, CancellationToken ct = default)
    {
        var config = await connections.GetAsync(connectionId, ct).ConfigureAwait(false);
        if (config is null)
        {
            return new MqttOperationResult(false, "Conexão não encontrada.");
        }

        // Client ID próprio: dois clientes com o mesmo ID se derrubariam no broker.
        var testConfig = new MqttConnection
        {
            Id = config.Id, Name = config.Name, Host = config.Host, Port = config.Port, UserName = config.UserName,
            ProtectedPassword = config.ProtectedPassword, UseTls = config.UseTls, CaCertificatePath = config.CaCertificatePath,
            ClientCertificatePath = config.ClientCertificatePath, ProtectedClientCertificatePassword = config.ProtectedClientCertificatePassword,
            AllowUntrustedCertificate = config.AllowUntrustedCertificate, KeepAliveSeconds = config.KeepAliveSeconds,
            CleanSession = true, ProtocolVersion = config.ProtocolVersion,
            ClientId = $"{config.EffectiveClientId(Environment.MachineName)}-teste",
        };
        using var client = new MqttClientFactory().CreateMqttClient();
        var watch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var result = await client.ConnectAsync(ExternalBrokerEndpoint.BuildOptions(testConfig, secrets, null, TimeSpan.FromSeconds(8)), timeout.Token).ConfigureAwait(false);
            if (result.ResultCode != MqttClientConnectResultCode.Success)
            {
                return new MqttOperationResult(false, $"O broker recusou a conexão: {ExternalBrokerEndpoint.Describe(result.ResultCode)}.");
            }

            await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), CancellationToken.None).ConfigureAwait(false);
            return new MqttOperationResult(true, $"Conectado a {config.Endpoint} em {watch.Elapsed.TotalMilliseconds:0} ms (MQTT {(config.ProtocolVersion == MqttProtocolVersion.V500 ? "5.0" : "3.1.1")}{(config.UseTls ? ", TLS" : string.Empty)}).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new MqttOperationResult(false, $"Sem resposta de {config.Endpoint} em 10 s.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new MqttOperationResult(false, $"Falha: {ExternalBrokerEndpoint.Describe(ex)}");
        }
    }

    /// <summary>Idempotente: o módulo para no encerramento do host e o contêiner de DI descarta de novo.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var holder in _external.Values)
            {
                await holder.Endpoint.DisposeAsync().ConfigureAwait(false);
            }

            _external.Clear();
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    private async ValueTask ReleaseAsync(Guid id)
    {
        ExternalBrokerEndpoint? toDispose = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_external.TryGetValue(id, out var holder) && --holder.References <= 0)
            {
                _external.Remove(id);
                toDispose = holder.Endpoint;
            }
        }
        finally
        {
            _gate.Release();
        }

        if (toDispose is not null)
        {
            await toDispose.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string Fingerprint(MqttConnection c) => JsonSerializer.Serialize(c);

    private sealed class Holder(ExternalBrokerEndpoint endpoint)
    {
        public ExternalBrokerEndpoint Endpoint { get; } = endpoint;

        public int References { get; set; }
    }
}
