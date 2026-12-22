using System.Text;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Mqtt;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodeControl.Protocols.Mqtt;

/// <summary>
/// Módulo MQTT do motor: liga o broker interno, as conexões, o explorer e a republicação ao ciclo de vida do
/// host (serviço do Windows ou modo integrado) e atende a interface por <see cref="IMqttRuntime"/>.
/// Recarrega a configuração sempre que o cadastro muda (evento do <see cref="AcquisitionEngine"/>).
/// </summary>
public sealed partial class MqttRuntimeService : IMqttRuntime, IHostedService, IAsyncDisposable
{
    public const int MaxManualPayloadBytes = 1024 * 1024;

    private readonly MqttConnectionHub _hub;
    private readonly MqttExplorer _explorer;
    private readonly MqttRepublisher _republisher;
    private readonly ISettingsRepository _settings;
    private readonly IMqttPublicationRepository _publications;
    private readonly AcquisitionEngine _engine;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _republishLoop;
    private Task? _sweepLoop;
    private int _disposed;

    public MqttRuntimeService(
        MqttConnectionHub hub,
        MqttHopRegistry hops,
        ISettingsRepository settings,
        IMqttPublicationRepository publications,
        IDeviceRepository devices,
        IVariableRepository variables,
        AcquisitionEngine engine,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        IEnumerable<CodeControl.Runtime.Buffering.IOfflineBuffer>? buffers = null)
    {
        _hub = hub;
        _settings = settings;
        _publications = publications;
        _engine = engine;
        _logger = loggerFactory.CreateLogger<MqttRuntimeService>();
        _explorer = new MqttExplorer(hub);
        _republisher = new MqttRepublisher(hub, publications, devices, variables, engine, hops, clock, loggerFactory.CreateLogger<MqttRepublisher>(), buffers?.FirstOrDefault());
    }

    public MqttBrokerHost Broker => _hub.Broker;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
        _engine.ConfigurationReloaded += OnConfigurationReloaded;
        var token = _stop.Token;
        _republishLoop = Task.Run(() => RunLoopAsync(_republisher.RunAsync, token), CancellationToken.None);
        _sweepLoop = Task.Run(() => RunLoopAsync(SweepAsync, token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.ConfigurationReloaded -= OnConfigurationReloaded;

        // Para a aquisição antes de fechar as conexões, para os dispositivos MQTT não entrarem em reconexão
        // no meio do encerramento (o RuntimeHostedService para o motor de novo depois, sem efeito).
        await _engine.StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (_stop is not null)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        foreach (var task in new[] { _republishLoop, _sweepLoop })
        {
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }

        await _republisher.DisposeAsync().ConfigureAwait(false);
        await _explorer.DisposeAsync().ConfigureAwait(false);
        await _hub.DisposeAsync().ConfigureAwait(false);
        await _hub.Broker.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Relê broker, conexões e republicações.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var broker = MqttBrokerSettings.Read(await _settings.GetAsync(MqttBrokerSettings.SettingsKey, ct).ConfigureAwait(false));
            await _hub.Broker.ApplyAsync(broker, ct).ConfigureAwait(false);
            await _hub.ReloadAsync(ct).ConfigureAwait(false);
            await _republisher.ReloadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    public Task<MqttBrokerStatus> GetBrokerStatusAsync(CancellationToken ct = default) => Task.FromResult(_hub.Broker.GetStatus());

    public Task<IReadOnlyList<MqttBrokerClient>> GetBrokerClientsAsync(CancellationToken ct = default) => _hub.Broker.GetClientsAsync();

    public Task<MqttOperationResult> DisconnectClientAsync(string clientId, string user, CancellationToken ct = default) =>
        _hub.Broker.DisconnectClientAsync(clientId, user);

    public Task<IReadOnlyList<MqttConnectionStatus>> GetConnectionStatusesAsync(CancellationToken ct = default) => _hub.GetStatusesAsync(ct);

    public async Task<IReadOnlyList<MqttPublicationStatus>> GetPublicationStatusesAsync(CancellationToken ct = default) =>
        _republisher.GetStatuses(await _publications.ListAsync(ct).ConfigureAwait(false));

    public Task<MqttExplorerSnapshot> GetExplorerTopicsAsync(Guid? connectionId, string? search, int max, CancellationToken ct = default) =>
        _explorer.GetTopicsAsync(connectionId, search, max, ct);

    public Task<IReadOnlyList<MqttExplorerMessage>> GetExplorerHistoryAsync(Guid? connectionId, string topic, CancellationToken ct = default) =>
        _explorer.GetHistoryAsync(connectionId, topic, ct);

    public async Task<MqttOperationResult> PublishAsync(MqttPublishRequest request, string user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var topic = request.Topic?.Trim() ?? string.Empty;
        if (MqttTopic.ValidateTopicName(topic) is { } topicError)
        {
            return new MqttOperationResult(false, topicError);
        }

        var payload = Encoding.UTF8.GetBytes(request.Payload ?? string.Empty);
        if (payload.Length > MaxManualPayloadBytes)
        {
            return new MqttOperationResult(false, $"O payload tem {payload.Length} bytes; o limite da publicação manual é {MaxManualPayloadBytes} bytes.");
        }

        if (request.Qos is < 0 or > 2)
        {
            return new MqttOperationResult(false, "O QoS deve ser 0, 1 ou 2.");
        }

        try
        {
            await using var lease = await _hub.AcquireAsync(request.ConnectionId, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await lease.Endpoint.WaitConnectedAsync(timeout.Token).ConfigureAwait(false);
            await lease.Endpoint.PublishAsync(new MqttOutboundMessage(topic, payload, request.Qos, request.Retain), timeout.Token).ConfigureAwait(false);
            LogManualPublish(_logger, topic, lease.Endpoint.Name, payload.Length, request.Retain, user);
            return new MqttOperationResult(true, $"Mensagem publicada em '{topic}' ({payload.Length} bytes, QoS {request.Qos}{(request.Retain ? ", retida" : string.Empty)}).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new MqttOperationResult(false, "Sem conexão com o broker em 10 s.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or MQTTnet.Exceptions.MqttCommunicationException)
        {
            return new MqttOperationResult(false, ex.Message);
        }
    }

    public Task<MqttOperationResult> TestConnectionAsync(Guid connectionId, CancellationToken ct = default) => _hub.TestAsync(connectionId, ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_stop is not null && !_stop.IsCancellationRequested)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _stop?.Dispose();
        _reloadGate.Dispose();
    }

    private async void OnConfigurationReloaded(object? sender, EventArgs e)
    {
        try
        {
            await ReloadAsync(_stop?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // encerrando
        }
        catch (Exception ex)
        {
            // async void: nenhuma exceção pode escapar. Registrada, não ocultada.
            LogReloadFailed(_logger, ex);
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            await _explorer.SweepAsync(DateTimeOffset.UtcNow).ConfigureAwait(false);
        }
    }

    private async Task RunLoopAsync(Func<CancellationToken, Task> loop, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await loop(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Um erro inesperado não derruba o módulo: registra e reinicia o laço.
                LogLoopFailed(_logger, ex);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publicação manual MQTT em '{Topic}' ({Endpoint}, {Bytes} bytes, retida: {Retain}) por {User}.")]
    private static partial void LogManualPublish(ILogger logger, string topic, string endpoint, int bytes, bool retain, string user);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao recarregar a configuração MQTT.")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Erro no laço do módulo MQTT; reiniciando.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);
}
