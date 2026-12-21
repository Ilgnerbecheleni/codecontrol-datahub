using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Mqtt;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using CoreVersion = CodeControl.Core.Mqtt.MqttProtocolVersion;

namespace CodeControl.Protocols.Mqtt;

/// <summary>
/// Conexão com um broker externo, compartilhada por todos que a usam (dispositivos, republicações, explorer).
/// Reconecta sozinha com espera progressiva e variação aleatória (seção 12) e refaz as assinaturas ao voltar.
/// </summary>
internal sealed partial class ExternalBrokerEndpoint : IMqttEndpoint, IAsyncDisposable
{
    private readonly ISecretProtector _secrets;
    private readonly ILogger _logger;
    private readonly IMqttClient _client;
    private readonly SubscriptionTable _subscriptions = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stop = new();
    private readonly BackoffPolicy _backoff = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
    private readonly RateMeter _in = new();
    private readonly RateMeter _out = new();
    private volatile MqttConnection _config;
    private volatile string? _disabledReason;
    private TaskCompletionSource _connected = NewSignal();
    private Task? _loop;
    private int _attempts;
    private DateTimeOffset? _connectedSince;
    private bool _warnedUntrusted;

    public ExternalBrokerEndpoint(MqttConnection config, ISecretProtector secrets, ILogger logger)
    {
        _config = config;
        _secrets = secrets;
        _logger = logger;
        _client = new MqttClientFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnMessageAsync;
        _client.DisconnectedAsync += OnDisconnectedAsync;
        _subscriptions.FilterAdded += (filter, qos) => _ = SubscribeRemoteAsync(filter, qos);
        _subscriptions.FilterRemoved += filter => _ = UnsubscribeRemoteAsync(filter);
    }

    public Guid ConnectionId => _config.Id;

    public string Name => _config.Name;

    public bool IsConnected => _client.IsConnected;

    public string? LastError { get; private set; }

    public string Fingerprint { get; private set; } = string.Empty;

    public void Start(string fingerprint)
    {
        Fingerprint = fingerprint;
        _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
    }

    /// <summary>Nova configuração (editada na interface): desconecta e reconecta com os novos parâmetros.</summary>
    public async Task ReconfigureAsync(MqttConnection config, string fingerprint)
    {
        _config = config;
        Fingerprint = fingerprint;
        _disabledReason = config.Enabled ? null : $"A conexão '{config.Name}' está desabilitada.";
        _attempts = 0;
        if (_client.IsConnected)
        {
            await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), CancellationToken.None).ConfigureAwait(false);
        }

        _wake.Release();
    }

    public async Task WaitConnectedAsync(CancellationToken ct)
    {
        if (_disabledReason is { } reason)
        {
            throw new InvalidOperationException(reason);
        }

        if (_client.IsConnected)
        {
            return;
        }

        _wake.Release(); // sem reconexão automática, quem precisa da conexão dispara a tentativa
        await Volatile.Read(ref _connected).Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public IDisposable Subscribe(string filter, int qos, Action<MqttInboundMessage> handler) => _subscriptions.Add(filter, qos, handler);

    public async Task PublishAsync(MqttOutboundMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!_client.IsConnected)
        {
            throw new InvalidOperationException($"A conexão MQTT '{Name}' está desconectada. {LastError}".Trim());
        }

        // MQTT 3.1.1 não tem propriedades de usuário: a marca de origem/saltos só vai no 5.0.
        var outbound = _config.ProtocolVersion == CoreVersion.V500 ? message : message with { Origin = null };
        var result = await _client.PublishAsync(MqttUserProperties.ToApplicationMessage(outbound), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"O broker recusou a publicação em '{message.Topic}': {result.ReasonCode} {result.ReasonString}".Trim());
        }

        _out.Add();
    }

    public MqttConnectionStatus GetStatus(int users) => new(
        _config.Id, _config.Name, _config.Endpoint, _client.IsConnected, users, _in.Total, _out.Total,
        _client.IsConnected ? _connectedSince : null, _attempts, _disabledReason ?? LastError);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _wake.Release();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // encerramento normal
            }
        }

        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is MQTTnet.Exceptions.MqttCommunicationException or OperationCanceledException or ObjectDisposedException)
        {
            LogDisconnectFailed(_logger, ex, Name);
        }

        _client.Dispose();
        _stop.Dispose();
        _wake.Dispose();
    }

    /// <summary>Monta as opções do cliente MQTTnet a partir do cadastro (também usada no "Testar conexão").</summary>
    internal static MqttClientOptions BuildOptions(MqttConnection c, ISecretProtector secrets, Func<MqttClientCertificateValidationEventArgs, bool>? validator, TimeSpan timeout)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(c.Host.Trim(), c.Port)
            .WithClientId(c.EffectiveClientId(Environment.MachineName))
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(c.KeepAliveSeconds))
            .WithTimeout(timeout)
            .WithProtocolVersion(c.ProtocolVersion == CoreVersion.V500 ? MQTTnet.Formatter.MqttProtocolVersion.V500 : MQTTnet.Formatter.MqttProtocolVersion.V311);
        builder = c.ProtocolVersion == CoreVersion.V500 ? builder.WithCleanStart(c.CleanSession) : builder.WithCleanSession(c.CleanSession);
        if (!string.IsNullOrWhiteSpace(c.UserName))
        {
            var password = c.ProtectedPassword is { Length: > 0 } p ? secrets.Unprotect(p) : string.Empty;
            builder = builder.WithCredentials(c.UserName, password);
        }

        if (c.UseTls)
        {
            X509Certificate2Collection? clientCertificates = null;
            if (!string.IsNullOrWhiteSpace(c.ClientCertificatePath))
            {
                var certPassword = c.ProtectedClientCertificatePassword is { Length: > 0 } cp ? secrets.Unprotect(cp) : null;
                clientCertificates = [X509CertificateLoader.LoadPkcs12FromFile(c.ClientCertificatePath, certPassword)];
            }

            X509Certificate2? ca = string.IsNullOrWhiteSpace(c.CaCertificatePath) ? null : X509CertificateLoader.LoadCertificateFromFile(c.CaCertificatePath);
            builder = builder.WithTlsOptions(o =>
            {
                o.UseTls(true)
                    .WithTargetHost(c.Host.Trim())
                    .WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13)
                    .WithCertificateValidationHandler(args => validator?.Invoke(args) ?? ValidateCertificate(args, c, ca));
                if (clientCertificates is not null)
                {
                    o.WithClientCertificates(clientCertificates);
                }
            });
        }

        return builder.Build();
    }

    /// <summary>
    /// Validação do certificado do broker: cadeia do sistema; ou, com um CA informado, a cadeia montada só com
    /// esse CA como raiz. Nome do host sempre conferido. "Aceitar certificado não confiável" pula tudo (laboratório).
    /// </summary>
    internal static bool ValidateCertificate(MqttClientCertificateValidationEventArgs args, MqttConnection c, X509Certificate2? ca)
    {
        if (c.AllowUntrustedCertificate)
        {
            return true;
        }

        if (args.SslPolicyErrors == SslPolicyErrors.None)
        {
            return true;
        }

        if (ca is null || args.SslPolicyErrors != SslPolicyErrors.RemoteCertificateChainErrors || args.Certificate is null)
        {
            return false;
        }

        using var server = X509CertificateLoader.LoadCertificate(args.Certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(server);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_disabledReason is null && !_client.IsConnected)
            {
                var config = _config;
                try
                {
                    if (config.AllowUntrustedCertificate && config.UseTls && !_warnedUntrusted)
                    {
                        _warnedUntrusted = true;
                        LogUntrusted(_logger, config.Name);
                    }

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var result = await _client.ConnectAsync(BuildOptions(config, _secrets, null, TimeSpan.FromSeconds(10)), timeout.Token).ConfigureAwait(false);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                    {
                        throw new InvalidOperationException($"O broker recusou a conexão: {Describe(result.ResultCode)}.");
                    }

                    _connectedSince = DateTimeOffset.UtcNow;
                    LastError = null;
                    if (_attempts > 0)
                    {
                        LogReconnected(_logger, config.Name, _attempts);
                    }
                    else
                    {
                        LogConnected(_logger, config.Name, config.Endpoint);
                    }

                    _attempts = 0;
                    foreach (var (filter, qos) in _subscriptions.Filters)
                    {
                        await SubscribeRemoteAsync(filter, qos).ConfigureAwait(false);
                    }

                    Interlocked.Exchange(ref _connected, NewSignal()).TrySetResult();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _attempts++;
                    LastError = ex is OperationCanceledException ? "Sem resposta do broker." : Describe(ex);
                    var delay = _backoff.GetDelay(_attempts);
                    LogConnectFailed(_logger, config.Name, config.Endpoint, LastError, (int)delay.TotalMilliseconds);
                    if (config.AutoReconnect)
                    {
                        try
                        {
                            await Task.Delay(delay, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }

                        continue;
                    }
                }
            }

            try
            {
                // Dorme até cair a conexão, mudar a configuração ou alguém pedir a conexão (sem reconexão automática).
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        _in.Add();
        var inbound = MqttUserProperties.ToInbound(e.ApplicationMessage, null, DateTimeOffset.UtcNow);
        _subscriptions.Dispatch(inbound, ex => LogHandlerFailed(_logger, ex, inbound.Topic));
        return Task.CompletedTask;
    }

    private Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs e)
    {
        if (e.ClientWasConnected && !_stop.IsCancellationRequested)
        {
            LastError = e.Exception is { } ex ? Describe(ex) : $"Conexão encerrada pelo broker ({e.Reason}).";
            LogDisconnected(_logger, Name, LastError);
            _wake.Release();
        }

        return Task.CompletedTask;
    }

    private async Task SubscribeRemoteAsync(string filter, int qos)
    {
        if (!_client.IsConnected)
        {
            return; // assina ao conectar
        }

        try
        {
            var topicFilter = new MqttTopicFilterBuilder().WithTopic(filter).WithQualityOfServiceLevel((MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2)).Build();
            var result = await _client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topicFilter).Build(), _stop.Token).ConfigureAwait(false);
            foreach (var item in result.Items)
            {
                if ((int)item.ResultCode > 2)
                {
                    LastError = $"O broker recusou a assinatura de '{filter}': {item.ResultCode}.";
                    LogSubscribeRejected(_logger, Name, filter, item.ResultCode.ToString());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            LogSubscribeFailed(_logger, ex, Name, filter);
        }
    }

    private async Task UnsubscribeRemoteAsync(string filter)
    {
        if (!_client.IsConnected || _stop.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await _client.UnsubscribeAsync(new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(filter).Build(), _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            LogSubscribeFailed(_logger, ex, Name, filter);
        }
    }

    internal static string Describe(MqttClientConnectResultCode code) => code switch
    {
        MqttClientConnectResultCode.BadUserNameOrPassword => "usuário ou senha inválidos",
        MqttClientConnectResultCode.NotAuthorized => "não autorizado (verifique usuário, senha e permissões)",
        MqttClientConnectResultCode.ClientIdentifierNotValid => "Client ID recusado",
        MqttClientConnectResultCode.ServerUnavailable or MqttClientConnectResultCode.ServerBusy => "broker indisponível ou ocupado",
        MqttClientConnectResultCode.QuotaExceeded => "limite de conexões do broker atingido",
        MqttClientConnectResultCode.UnsupportedProtocolVersion => "versão do protocolo não suportada pelo broker",
        _ => code.ToString(),
    };

    internal static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null && inner is MQTTnet.Exceptions.MqttCommunicationException)
        {
            inner = inner.InnerException;
        }

        return inner switch
        {
            MQTTnet.Adapter.MqttConnectingFailedException failed => $"O broker recusou a conexão: {failed.Message}",
            System.Net.Sockets.SocketException socket => $"Sem conexão com o broker ({socket.SocketErrorCode}).",
            AuthenticationException auth => $"Falha de TLS: {auth.Message}",
            _ => inner.Message,
        };
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [LoggerMessage(Level = LogLevel.Information, Message = "Conexão MQTT '{Name}' estabelecida com {Endpoint}.")]
    private static partial void LogConnected(ILogger logger, string name, string endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "Conexão MQTT '{Name}' restabelecida após {Attempts} tentativa(s).")]
    private static partial void LogReconnected(ILogger logger, string name, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão MQTT '{Name}' ({Endpoint}) falhou: {Reason} Nova tentativa em {DelayMs} ms.")]
    private static partial void LogConnectFailed(ILogger logger, string name, string endpoint, string reason, int delayMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão MQTT '{Name}' perdida: {Reason}")]
    private static partial void LogDisconnected(ILogger logger, string name, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão MQTT '{Name}' aceita certificado TLS não confiável. Use só em laboratório.")]
    private static partial void LogUntrusted(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão MQTT '{Name}': assinatura de '{Filter}' recusada ({Reason}).")]
    private static partial void LogSubscribeRejected(ILogger logger, string name, string filter, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão MQTT '{Name}': falha ao assinar/cancelar '{Filter}'.")]
    private static partial void LogSubscribeFailed(ILogger logger, Exception exception, string name, string filter);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão MQTT '{Name}': erro ao desconectar.")]
    private static partial void LogDisconnectFailed(ILogger logger, Exception exception, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "Erro ao entregar mensagem de '{Topic}' a um consumidor.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string topic);
}
