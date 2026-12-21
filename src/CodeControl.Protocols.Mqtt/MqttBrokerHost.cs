using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Mqtt;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace CodeControl.Protocols.Mqtt;

/// <summary>
/// Broker MQTT integrado (seção 11), sobre o servidor do MQTTnet. Além de atender clientes externos, é um
/// <see cref="IMqttEndpoint"/> para o próprio DataHub: dispositivos e republicações usam o broker interno
/// sem abrir uma conexão TCP nem precisar de credencial.
/// <para>Segurança: autenticação obrigatória (anônimo só se o administrador liberar), permissões por tópico,
/// limite de conexões e de payload, escuta padrão só em 127.0.0.1 e sem IPv6 implícito.</para>
/// </summary>
public sealed partial class MqttBrokerHost(IPasswordHasher hasher, ISecretProtector secrets, ILogger<MqttBrokerHost> logger) : IMqttEndpoint, IAsyncDisposable
{
    /// <summary>Client ID usado nas publicações feitas pelo próprio DataHub no broker interno.</summary>
    public const string InternalClientId = "codecontrol-datahub";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;
    private readonly SubscriptionTable _local = new();
    private readonly ConcurrentDictionary<string, ClientInfo> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, VerifiedCredential> _verified = new(StringComparer.Ordinal);
    private readonly RateMeter _in = new();
    private readonly RateMeter _out = new();
    private readonly RecentErrors _errors = new();
    private long _bytesIn;
    private long _bytesOut;
    private long _rejected;
    private long _dropped;
    private MqttServer? _server;
    private X509Certificate2? _certificate;
    private volatile MqttBrokerSettings _settings = new();
    private string _appliedFingerprint = string.Empty;
    private DateTimeOffset? _startedAt;

    public string Name => "Broker interno";

    public bool IsConnected => _server?.IsStarted == true;

    public string? LastError { get; private set; }

    public MqttBrokerSettings Settings => _settings;

    /// <summary>Tópicos vistos pelo broker (alimenta o MQTT Explorer do broker interno).</summary>
    internal MqttTopicStore Explorer { get; } = new();

    /// <summary>Aplica a configuração: inicia, para ou reinicia o broker só quando algo mudou.</summary>
    public async Task ApplyAsync(MqttBrokerSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fingerprint = settings.Write();
            _settings = settings;
            _verified.Clear(); // senha ou usuário podem ter mudado
            if (fingerprint == _appliedFingerprint && (IsConnected || !settings.Enabled))
            {
                return;
            }

            await StopCoreAsync().ConfigureAwait(false);
            _appliedFingerprint = fingerprint;
            if (!settings.Enabled)
            {
                LastError = null;
                return;
            }

            var errors = settings.Validate().ToList();
            if (errors.Count > 0)
            {
                Fail($"Configuração do broker inválida: {string.Join(" ", errors.Select(e => e.Message))}");
                return;
            }

            try
            {
                await StartCoreAsync(settings).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or CryptographicException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Porta em uso, certificado inválido etc.: registra e mostra na tela; o restante do DataHub segue.
                LogStartFailed(logger, ex, settings.ListenAddress, settings.Port);
                Fail($"Não foi possível iniciar o broker: {ex.Message}");
                await StopCoreAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task WaitConnectedAsync(CancellationToken ct) =>
        IsConnected
            ? Task.CompletedTask
            : throw new InvalidOperationException(_settings.Enabled
                ? $"O broker MQTT interno não está em execução. {LastError}".Trim()
                : "O broker MQTT interno está desligado. Habilite-o na tela Broker MQTT ou escolha uma conexão externa.");

    public IDisposable Subscribe(string filter, int qos, Action<MqttInboundMessage> handler)
    {
        var subscription = _local.Add(filter, qos, handler);
        var server = _server;
        if (server is not null)
        {
            // Como um cliente MQTT, quem assina recebe as mensagens retidas que casam com o filtro.
            _ = DeliverRetainedAsync(server, filter, handler);
        }

        return subscription;
    }

    public async Task PublishAsync(MqttOutboundMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var server = _server;
        if (server is null || !server.IsStarted)
        {
            await WaitConnectedAsync(ct).ConfigureAwait(false);
            server = _server!;
        }

        var injected = new InjectedMqttApplicationMessage(MqttUserProperties.ToApplicationMessage(message)) { SenderClientId = InternalClientId };
        await server.InjectApplicationMessage(injected, ct).ConfigureAwait(false);
    }

    public MqttBrokerStatus GetStatus()
    {
        var s = _settings;
        var now = DateTimeOffset.UtcNow;
        return new MqttBrokerStatus(
            s.Enabled,
            IsConnected,
            s.ListenAddress,
            s.Port,
            !s.DisablePlainPort,
            s.TlsEnabled,
            s.TlsPort,
            s.AllowAnonymous,
            s.Users.Count(u => u.Enabled),
            _clients.Count,
            s.MaxConnections,
            _in.PerSecond(now),
            _out.PerSecond(now),
            _in.Total,
            _out.Total,
            Interlocked.Read(ref _bytesIn),
            Interlocked.Read(ref _bytesOut),
            Interlocked.Read(ref _rejected),
            Interlocked.Read(ref _dropped),
            Explorer.Count,
            _startedAt,
            _errors.Snapshot());
    }

    public async Task<IReadOnlyList<MqttBrokerClient>> GetClientsAsync()
    {
        var server = _server;
        if (server is null || !server.IsStarted)
        {
            return [];
        }

        var statuses = await server.GetClientsAsync().ConfigureAwait(false);
        return statuses
            .Select(c =>
            {
                _clients.TryGetValue(c.Id, out var info);
                var last = Max(c.LastPacketReceivedTimestamp, c.LastPacketSentTimestamp);
                return new MqttBrokerClient(
                    c.Id,
                    info?.RemoteAddress ?? c.RemoteEndPoint?.ToString(),
                    info?.UserName,
                    c.ProtocolVersion.ToString().Replace("V", string.Empty, StringComparison.Ordinal) switch { "311" => "3.1.1", "500" => "5.0", "310" => "3.1", var v => v },
                    info?.ConnectedAt ?? new DateTimeOffset(DateTime.SpecifyKind(c.ConnectedTimestamp, DateTimeKind.Utc)),
                    new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc)),
                    c.ReceivedApplicationMessagesCount,
                    c.SentApplicationMessagesCount,
                    c.BytesReceived,
                    c.BytesSent);
            })
            .OrderBy(c => c.ClientId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<MqttOperationResult> DisconnectClientAsync(string clientId, string user)
    {
        var server = _server;
        if (server is null || !server.IsStarted)
        {
            return new MqttOperationResult(false, "O broker interno não está em execução.");
        }

        if (!_clients.ContainsKey(clientId))
        {
            return new MqttOperationResult(false, $"O cliente '{clientId}' não está conectado.");
        }

        await server.DisconnectClientAsync(clientId, new MqttServerClientDisconnectOptions
        {
            ReasonCode = MqttDisconnectReasonCode.AdministrativeAction,
            ReasonString = "Desconectado pelo administrador do CodeControl DataHub.",
        }).ConfigureAwait(false);
        LogClientKicked(logger, clientId, user);
        return new MqttOperationResult(true, $"Cliente '{clientId}' desconectado.");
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
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    private async Task StartCoreAsync(MqttBrokerSettings s)
    {
        var address = IPAddress.Parse(s.ListenAddress);
        var builder = new MqttServerOptionsBuilder()
            .WithPersistentSessions(s.PersistentSessions)
            .WithMaxPendingMessagesPerClient(10_000);
        builder = s.TlsEnabled && s.DisablePlainPort
            ? builder.WithoutDefaultEndpoint()
            : builder.WithDefaultEndpoint()
                .WithDefaultEndpointBoundIPAddress(address)
                .WithDefaultEndpointBoundIPV6Address(IPAddress.None) // nada de escutar em IPv6 sem o administrador pedir
                .WithDefaultEndpointPort(s.Port);

        if (s.TlsEnabled)
        {
            var password = s.ProtectedTlsCertificatePassword is { } p ? secrets.Unprotect(p) : null;
            _certificate = X509CertificateLoader.LoadPkcs12FromFile(s.TlsCertificatePath!, password);
            if (!_certificate.HasPrivateKey)
            {
                throw new CryptographicException("O certificado do broker precisa conter a chave privada (arquivo .pfx).");
            }

            builder = builder.WithEncryptedEndpoint()
                .WithEncryptedEndpointBoundIPAddress(address)
                .WithEncryptedEndpointBoundIPV6Address(IPAddress.None)
                .WithEncryptedEndpointPort(s.TlsPort)
                .WithEncryptionCertificate(_certificate)
                .WithEncryptionSslProtocol(SslProtocols.Tls12 | SslProtocols.Tls13);
        }

        var server = new MqttServerFactory().CreateMqttServer(builder.Build());
        server.ValidatingConnectionAsync += OnValidatingConnectionAsync;
        server.ClientConnectedAsync += OnClientConnectedAsync;
        server.ClientDisconnectedAsync += OnClientDisconnectedAsync;
        server.InterceptingPublishAsync += OnInterceptingPublishAsync;
        server.InterceptingSubscriptionAsync += OnInterceptingSubscriptionAsync;
        server.InterceptingClientEnqueueAsync += OnClientEnqueueAsync;
        await server.StartAsync().ConfigureAwait(false);
        _server = server;
        _startedAt = DateTimeOffset.UtcNow;
        LastError = null;
        LogStarted(logger, s.ListenAddress, s.Port, s.TlsEnabled ? s.TlsPort : 0, s.AllowAnonymous);
        if (s.ExposedToNetwork)
        {
            LogExposed(logger, s.ListenAddress);
        }
    }

    private async Task StopCoreAsync()
    {
        var server = _server;
        _server = null;
        _clients.Clear();
        if (server is not null)
        {
            try
            {
                await server.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                server.Dispose();
                _startedAt = null;
                LogStopped(logger);
            }
        }

        _certificate?.Dispose();
        _certificate = null;
    }

    private Task OnValidatingConnectionAsync(ValidatingConnectionEventArgs e)
    {
        var s = _settings;
        if (_clients.Count >= s.MaxConnections)
        {
            e.ReasonCode = MqttConnectReasonCode.QuotaExceeded;
            Reject($"Conexão de '{e.ClientId}' recusada: limite de {s.MaxConnections} conexões atingido.");
            return Task.CompletedTask;
        }

        if (string.Equals(e.ClientId, InternalClientId, StringComparison.Ordinal))
        {
            e.ReasonCode = MqttConnectReasonCode.ClientIdentifierNotValid;
            Reject($"Conexão recusada: o Client ID '{InternalClientId}' é reservado.");
            return Task.CompletedTask;
        }

        if (string.IsNullOrEmpty(e.UserName))
        {
            if (!s.AllowAnonymous)
            {
                e.ReasonCode = MqttConnectReasonCode.NotAuthorized;
                Reject($"Conexão anônima de '{e.ClientId}' ({e.RemoteEndPoint}) recusada: o broker exige usuário e senha.");
            }

            return Task.CompletedTask;
        }

        var user = s.FindUser(e.UserName);
        if (user is null || !user.Enabled || !VerifyPassword(user, e.Password ?? string.Empty))
        {
            e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
            // Nunca registra a senha recebida, só o usuário.
            Reject($"Usuário ou senha inválidos para '{e.UserName}' (cliente '{e.ClientId}', {e.RemoteEndPoint}).");
        }

        return Task.CompletedTask;
    }

    private Task OnClientConnectedAsync(ClientConnectedEventArgs e)
    {
        var remote = e.RemoteEndPoint?.ToString() ?? "?";
        _clients[e.ClientId] = new ClientInfo(remote, e.UserName, DateTimeOffset.UtcNow);
        LogClientConnected(logger, e.ClientId, e.UserName ?? "anônimo", remote);
        return Task.CompletedTask;
    }

    private Task OnClientDisconnectedAsync(ClientDisconnectedEventArgs e)
    {
        _clients.TryRemove(e.ClientId, out _);
        LogClientDisconnected(logger, e.ClientId, e.DisconnectType);
        return Task.CompletedTask;
    }

    private Task OnInterceptingPublishAsync(InterceptingPublishEventArgs e)
    {
        var s = _settings;
        var message = e.ApplicationMessage;
        var internalSender = e.ClientId == InternalClientId;
        if (!internalSender && !CanPublish(s, e.UserName, message.Topic))
        {
            e.ProcessPublish = false;
            e.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
            Drop($"Publicação de '{e.ClientId}' em '{message.Topic}' negada: sem permissão de publicar neste tópico.");
            return Task.CompletedTask;
        }

        var size = message.Payload.Length;
        if (size > s.MaxPayloadBytes)
        {
            e.ProcessPublish = false;
            e.Response.ReasonCode = MqttPubAckReasonCode.PayloadFormatInvalid;
            Drop($"Mensagem de '{e.ClientId}' em '{message.Topic}' descartada: {size} bytes excede o limite de {s.MaxPayloadBytes} bytes.");
            return Task.CompletedTask;
        }

        if (!s.RetainEnabled && message.Retain)
        {
            message.Retain = false;
        }

        _in.Add();
        Interlocked.Add(ref _bytesIn, size);
        var inbound = MqttUserProperties.ToInbound(message, e.ClientId, DateTimeOffset.UtcNow);
        Explorer.Record(inbound);
        _local.Dispatch(inbound, ex => LogLocalHandlerFailed(logger, ex, message.Topic));
        return Task.CompletedTask;
    }

    private Task OnInterceptingSubscriptionAsync(InterceptingSubscriptionEventArgs e)
    {
        var filter = e.TopicFilter.Topic;
        if (!CanSubscribe(_settings, e.UserName, filter))
        {
            e.ProcessSubscription = false;
            e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
            Drop($"Assinatura de '{e.ClientId}' em '{filter}' negada: sem permissão de assinar este tópico.");
        }

        return Task.CompletedTask;
    }

    private Task OnClientEnqueueAsync(InterceptingClientApplicationMessageEnqueueEventArgs e)
    {
        _out.Add();
        Interlocked.Add(ref _bytesOut, e.ApplicationMessage.Payload.Length);
        return Task.CompletedTask;
    }

    private static bool CanPublish(MqttBrokerSettings s, string? userName, string topic) =>
        string.IsNullOrEmpty(userName)
            ? s.AllowAnonymous && s.AnonymousPermissions.Any(p => p.CanPublish && MqttTopic.Matches(p.Filter, topic))
            : s.FindUser(userName) is { Enabled: true } user && user.CanPublish(topic);

    private static bool CanSubscribe(MqttBrokerSettings s, string? userName, string filter) =>
        string.IsNullOrEmpty(userName)
            ? s.AllowAnonymous && s.AnonymousPermissions.Any(p => p.CanSubscribe && MqttTopic.IsCoveredBy(filter, p.Filter))
            : s.FindUser(userName) is { Enabled: true } user && user.CanSubscribe(filter);

    /// <summary>
    /// PBKDF2 é lento de propósito (~0,3 s). Clientes reconectam com frequência; depois de uma verificação bem
    /// sucedida, guardamos só o SHA-256 da senha aceita (em memória) para não repetir o custo a cada conexão.
    /// </summary>
    private bool VerifyPassword(MqttBrokerUser user, string password)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        if (_verified.TryGetValue(user.UserName, out var cached) && cached.PasswordHash == user.PasswordHash &&
            CryptographicOperations.FixedTimeEquals(cached.Digest, digest))
        {
            return true;
        }

        if (!hasher.Verify(password, user.PasswordHash))
        {
            return false;
        }

        _verified[user.UserName] = new VerifiedCredential(user.PasswordHash, digest);
        return true;
    }

    private async Task DeliverRetainedAsync(MqttServer server, string filter, Action<MqttInboundMessage> handler)
    {
        try
        {
            var retained = await server.GetRetainedMessagesAsync().ConfigureAwait(false);
            foreach (var message in retained.Where(m => MqttTopic.Matches(filter, m.Topic)))
            {
                handler(MqttUserProperties.ToInbound(message, null, DateTimeOffset.UtcNow) with { Retain = true });
            }
        }
        catch (Exception ex)
        {
            LogLocalHandlerFailed(logger, ex, filter);
        }
    }

    private void Reject(string message)
    {
        Interlocked.Increment(ref _rejected);
        _errors.Add(message);
        LogRejected(logger, message);
    }

    private void Drop(string message)
    {
        Interlocked.Increment(ref _dropped);
        _errors.Add(message);
        LogDropped(logger, message);
    }

    private void Fail(string message)
    {
        LastError = message;
        _errors.Add(message);
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private sealed record ClientInfo(string? RemoteAddress, string? UserName, DateTimeOffset ConnectedAt);

    private sealed record VerifiedCredential(string PasswordHash, byte[] Digest);

    [LoggerMessage(Level = LogLevel.Information, Message = "Broker MQTT interno iniciado em {Address}:{Port} (TLS: {TlsPort}, anônimo: {Anonymous}).")]
    private static partial void LogStarted(ILogger logger, string address, int port, int tlsPort, bool anonymous);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker MQTT exposto na rede ({Address}). Confirme o firewall e as permissões dos usuários.")]
    private static partial void LogExposed(ILogger logger, string address);

    [LoggerMessage(Level = LogLevel.Information, Message = "Broker MQTT interno parado.")]
    private static partial void LogStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao iniciar o broker MQTT em {Address}:{Port}.")]
    private static partial void LogStartFailed(ILogger logger, Exception exception, string address, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cliente MQTT '{ClientId}' conectado (usuário {User}, {Remote}).")]
    private static partial void LogClientConnected(ILogger logger, string clientId, string user, string remote);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cliente MQTT '{ClientId}' desconectado ({Reason}).")]
    private static partial void LogClientDisconnected(ILogger logger, string clientId, MqttClientDisconnectType reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cliente MQTT '{ClientId}' desconectado por {User}.")]
    private static partial void LogClientKicked(ILogger logger, string clientId, string user);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker MQTT: {Message}")]
    private static partial void LogRejected(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker MQTT: {Message}")]
    private static partial void LogDropped(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "Erro ao entregar mensagem de '{Topic}' a um consumidor interno.")]
    private static partial void LogLocalHandlerFailed(ILogger logger, Exception exception, string topic);
}
