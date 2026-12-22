using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Core.Abstractions;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodeControl.Runtime.Ipc;

public sealed class RuntimePipeOptions
{
    public string PipeName { get; set; } = RuntimeProtocol.DefaultPipeName;

    /// <summary>Conexões simultâneas (cada janela da interface usa uma).</summary>
    public int MaxClients { get; set; } = 8;

    /// <summary>Cliente sem enviar nada por este tempo é desconectado (a interface consulta 2×/s).</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Pasta de dados do serviço, informada à interface para que as duas usem o mesmo banco.</summary>
    public string DataDirectory { get; set; } = string.Empty;
}

/// <summary>
/// Servidor Named Pipes do serviço: atende a interface (uma conexão por janela), traduzindo cada
/// <see cref="RuntimeRequest"/> em chamadas ao <see cref="AcquisitionEngine"/>.
/// <para>
/// Segurança (Windows): o pipe só aceita SYSTEM, Administradores e usuários autenticados
/// <b>locais</b> — acesso pela rede (SID NETWORK) é negado. Mensagens têm tamanho máximo e
/// conexões ociosas são encerradas.
/// </para>
/// </summary>
public sealed partial class RuntimePipeServer(
    AcquisitionEngine engine,
    RuntimePipeOptions options,
    IServiceProvider services,
    ILogger<RuntimePipeServer> logger) : BackgroundService
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly ILogFeed? _logFeed = services.GetService<ILogFeed>();
    private readonly PipeAuthorizer _authorizer = new(services.GetService<IUserRepository>(), services.GetService<IUserGroupRepository>(), services.GetService<TimeProvider>() ?? TimeProvider.System);
    private int _activeClients;

    public int ActiveClients => Volatile.Read(ref _activeClients);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogListening(logger, options.PipeName);
        var clients = new List<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                clients.RemoveAll(t => t.IsCompleted);
                clients.Add(Task.Run(() => HandleClientAsync(connected, stoppingToken), CancellationToken.None));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException ex)
            {
                // Todas as instâncias ocupadas ou pipe em uso por outro processo: espera e tenta de novo.
                LogAcceptFailed(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        await Task.WhenAll(clients).ConfigureAwait(false);
    }

    private NamedPipeServerStream CreatePipe()
    {
        if (OperatingSystem.IsWindows())
        {
            return NamedPipeServerStreamAcl.Create(
                options.PipeName, PipeDirection.InOut, options.MaxClients, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 0, CreateSecurity());
        }

        // Linux/macOS (desenvolvimento e testes): socket de domínio Unix, protegido pelas permissões do arquivo.
        return new NamedPipeServerStream(options.PipeName, PipeDirection.InOut, options.MaxClients, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        var clientNumber = Interlocked.Increment(ref _activeClients);
        var osUser = TryGetClientUser(pipe);
        LogClientConnected(logger, osUser, clientNumber);
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                while (!stoppingToken.IsCancellationRequested && pipe.IsConnected)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    idle.CancelAfter(options.IdleTimeout);
                    RuntimeRequest? request;
                    try
                    {
                        request = await RuntimeProtocol.ReadAsync<RuntimeRequest>(pipe, idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        LogIdleTimeout(logger, osUser);
                        return;
                    }

                    if (request is null)
                    {
                        return; // cliente fechou
                    }

                    var response = await DispatchAsync(request, osUser, stoppingToken).ConfigureAwait(false);
                    await RuntimeProtocol.WriteAsync(pipe, response, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ObjectDisposedException)
        {
            // Mensagem inválida ou conexão quebrada: encerra só este cliente.
            LogClientError(logger, ex, osUser);
        }
        finally
        {
            Interlocked.Decrement(ref _activeClients);
            LogClientDisconnected(logger, osUser);
        }
    }

    internal async Task<RuntimeResponse> DispatchAsync(RuntimeRequest request, string osUser, CancellationToken ct)
    {
        if (request.Version != RuntimeProtocol.Version)
        {
            return new RuntimeResponse(request.Id, false,
                $"Versão de protocolo incompatível: interface {request.Version}, serviço {RuntimeProtocol.Version}. Atualize os dois para a mesma versão.");
        }

        try
        {
            if (await _authorizer.CheckAsync(request, ct).ConfigureAwait(false) is { } denied)
            {
                LogDenied(logger, request.Command.ToString(), request.User ?? "?", osUser);
                return new RuntimeResponse(request.Id, false, denied);
            }

            switch (request.Command)
            {
                case RuntimeCommand.Hello:
                    return new RuntimeResponse(request.Id, true, Server: ServerInfo());
                case RuntimeCommand.Poll:
                    return new RuntimeResponse(request.Id, true, Poll: Poll(request.LogsAfter));
                case RuntimeCommand.Start:
                    LogCommand(logger, "iniciar", request.User ?? "?", osUser);
                    await engine.StartAsync(ct).ConfigureAwait(false);
                    await SaveDesiredStateAsync(AcquisitionState.Running, ct).ConfigureAwait(false);
                    break;
                case RuntimeCommand.Pause:
                    LogCommand(logger, "pausar", request.User ?? "?", osUser);
                    await engine.PauseAsync(ct).ConfigureAwait(false);
                    await SaveDesiredStateAsync(AcquisitionState.Paused, ct).ConfigureAwait(false);
                    break;
                case RuntimeCommand.Stop:
                    LogCommand(logger, "parar", request.User ?? "?", osUser);
                    await engine.StopAsync(ct).ConfigureAwait(false);
                    await SaveDesiredStateAsync(AcquisitionState.Stopped, ct).ConfigureAwait(false);
                    break;
                case RuntimeCommand.Reload:
                    await engine.ReloadConfigurationAsync(ct).ConfigureAwait(false);
                    break;
                case RuntimeCommand.Write when request.VariableId is { } variableId && request.Value is { } value:
                    LogCommand(logger, "escrever", request.User ?? "?", osUser);
                    return new RuntimeResponse(request.Id, true, Write: await engine.WriteValueAsync(variableId, value, $"{request.User ?? "?"} (Windows: {osUser})", ct).ConfigureAwait(false));
                case RuntimeCommand.Mqtt when request.Mqtt is { } mqttRequest:
                    if (services.GetService<IMqttRuntime>() is not { } mqtt)
                    {
                        return new RuntimeResponse(request.Id, false, "O módulo MQTT não está instalado neste serviço.");
                    }

                    if (mqttRequest.Operation is MqttOperation.Publish or MqttOperation.DisconnectClient)
                    {
                        LogCommand(logger, mqttRequest.Operation == MqttOperation.Publish ? "publicar MQTT" : "desconectar cliente MQTT", request.User ?? "?", osUser);
                    }

                    return new RuntimeResponse(request.Id, true, Mqtt: await MqttRequestDispatcher.DispatchAsync(mqtt, mqttRequest, $"{request.User ?? "?"} (Windows: {osUser})", ct).ConfigureAwait(false));
                case RuntimeCommand.Storage when request.Storage is { } storageRequest:
                    if (services.GetService<IStorageRuntime>() is not { } storage)
                    {
                        return new RuntimeResponse(request.Id, false, "O módulo de armazenamento não está instalado neste serviço.");
                    }

                    if (storageRequest.Operation is StorageOperation.ApplyStructure or StorageOperation.Cleanup or StorageOperation.Compact)
                    {
                        LogCommand(logger, storageRequest.Operation switch { StorageOperation.ApplyStructure => "aplicar estrutura de banco", StorageOperation.Cleanup => "limpar histórico", _ => "compactar histórico" }, request.User ?? "?", osUser);
                    }

                    return new RuntimeResponse(request.Id, true, Storage: await StorageRequestDispatcher.DispatchAsync(storage, storageRequest, $"{request.User ?? "?"} (Windows: {osUser})", ct).ConfigureAwait(false));
                case RuntimeCommand.Alarms when request.Alarms is { } alarmRequest:
                    if (services.GetService<IAlarmRuntime>() is not { } alarms)
                    {
                        return new RuntimeResponse(request.Id, false, "O módulo de alarmes não está instalado neste serviço.");
                    }

                    if (alarmRequest.Operation is AlarmOperation.Acknowledge or AlarmOperation.TestEmail or AlarmOperation.RetryNotifications)
                    {
                        LogCommand(logger, alarmRequest.Operation switch { AlarmOperation.Acknowledge => "reconhecer alarme", AlarmOperation.TestEmail => "enviar e-mail de teste", _ => "reenviar notificações" }, request.User ?? "?", osUser);
                    }

                    // No reconhecimento fica o nome do usuário da interface (é o que aparece no histórico de alarmes).
                    var alarmUser = alarmRequest.Operation == AlarmOperation.Acknowledge ? request.User ?? osUser : $"{request.User ?? "?"} (Windows: {osUser})";
                    return new RuntimeResponse(request.Id, true, Alarms: await AlarmRequestDispatcher.DispatchAsync(alarms, alarmRequest, alarmUser, ct).ConfigureAwait(false));
                case RuntimeCommand.License when request.License is { } licenseRequest:
                    var licenses = services.GetRequiredService<Core.Licensing.ILicenseProvider>();
                    if (licenseRequest.Operation == LicenseOperation.Activate)
                    {
                        LogCommand(logger, "ativar licença", request.User ?? "?", osUser);
                        var activation = await licenses.ActivateAsync(licenseRequest.LicenseText ?? string.Empty, request.User ?? osUser, ct).ConfigureAwait(false);
                        if (activation.Success)
                        {
                            await engine.ReloadConfigurationAsync(ct).ConfigureAwait(false);
                        }

                        return new RuntimeResponse(request.Id, true, License: new LicenseResponse(activation.Status, activation.Success, activation.Message));
                    }

                    return new RuntimeResponse(request.Id, true, License: new LicenseResponse(await licenses.GetStatusAsync(ct).ConfigureAwait(false)));
                case RuntimeCommand.Reports when request.Reports is { } reportRequest:
                    if (services.GetService<IReportRuntime>() is not { } reports)
                    {
                        return new RuntimeResponse(request.Id, false, "O módulo de relatórios não está instalado neste serviço.");
                    }

                    if (reportRequest.Operation == ReportOperation.RunNow)
                    {
                        LogCommand(logger, "gerar relatório", request.User ?? "?", osUser);
                    }

                    return new RuntimeResponse(request.Id, true, Reports: await ReportRequestDispatcher.DispatchAsync(reports, reportRequest, request.User ?? osUser, ct).ConfigureAwait(false));
                case RuntimeCommand.TestConnection when request.DeviceId is { } id:
                    return new RuntimeResponse(request.Id, true, Test: await engine.TestConnectionAsync(id, ct).ConfigureAwait(false));
                default:
                    return new RuntimeResponse(request.Id, false, $"Comando inválido: {request.Command}.");
            }

            return new RuntimeResponse(request.Id, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCommandFailed(logger, ex, request.Command.ToString());
            return new RuntimeResponse(request.Id, false, ex.Message);
        }
    }

    private static readonly string ServerVersion =
        (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(RuntimePipeServer).Assembly)
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? typeof(RuntimePipeServer).Assembly.GetName().Version?.ToString(3)
        ?? "?";

    private RuntimeServerInfo ServerInfo() => new(
        RuntimeProtocol.Version,
        ServerVersion,
        engine.HostDescription,
        Environment.ProcessId,
        Environment.MachineName,
        _startedAt,
        options.DataDirectory);

    private RuntimePollResult Poll(long logsAfter)
    {
        IReadOnlyList<LogEntry> logs = [];
        if (_logFeed is not null)
        {
            logs = [.. _logFeed.Snapshot().Where(e => e.Sequence > logsAfter).TakeLast(RuntimeProtocol.MaxLogsPerPoll)];
        }

        return new RuntimePollResult(engine.State, engine.GetStatistics(), engine.GetDeviceStatuses(), engine.GetVariableSnapshots(), logs);
    }

    private async Task SaveDesiredStateAsync(AcquisitionState state, CancellationToken ct)
    {
        if (services.GetService<ISettingsRepository>() is { } settings)
        {
            await settings.SetAsync(RuntimeHostedService.DesiredStateKey, state.ToString(), ct).ConfigureAwait(false);
        }
    }

    private static string TryGetClientUser(NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "local";
        }

        try
        {
            return pipe.GetImpersonationUserName();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return "desconhecido";
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Aguardando a interface no pipe '{PipeName}'.")]
    private static partial void LogListening(ILogger logger, string pipeName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Falha ao aceitar conexão no pipe.")]
    private static partial void LogAcceptFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Interface conectada (usuário do Windows: {OsUser}; conexões: {Count}).")]
    private static partial void LogClientConnected(ILogger logger, string osUser, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Interface desconectada (usuário do Windows: {OsUser}).")]
    private static partial void LogClientDisconnected(ILogger logger, string osUser);

    [LoggerMessage(Level = LogLevel.Information, Message = "Conexão ociosa encerrada (usuário do Windows: {OsUser}).")]
    private static partial void LogIdleTimeout(ILogger logger, string osUser);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão com a interface encerrada por erro (usuário do Windows: {OsUser}).")]
    private static partial void LogClientError(ILogger logger, Exception ex, string osUser);

    [LoggerMessage(Level = LogLevel.Information, Message = "Comando '{Action}' recebido de {User} (usuário do Windows: {OsUser}).")]
    private static partial void LogCommand(ILogger logger, string action, string user, string osUser);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao executar o comando {Command}.")]
    private static partial void LogCommandFailed(ILogger logger, Exception ex, string command);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Comando '{Command}' recusado: usuário '{User}' (Windows: {OsUser}) sem permissão.")]
    private static partial void LogDenied(ILogger logger, string command, string user, string osUser);
}
