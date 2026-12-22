using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Api;
using CodeControl.Core.Values;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodeControl.Api;

public static class DependencyInjection
{
    /// <summary>API REST de leitura (desligada até ser configurada em Configurações). Requer o motor e o cadastro.</summary>
    public static IServiceCollection AddRestApi(this IServiceCollection services)
    {
        services.AddSingleton<RestApiHost>();
        services.AddHostedService(sp => sp.GetRequiredService<RestApiHost>());
        return services;
    }
}

/// <summary>
/// Sobe e derruba o Kestrel conforme a configuração gravada (conferida a cada poucos segundos, então ligar,
/// desligar ou trocar a porta na interface vale sem reiniciar o serviço). Só leitura: nenhuma rota escreve no CLP.
/// </summary>
public sealed partial class RestApiHost(
    ISettingsRepository settings,
    IRuntimeClient runtime,
    IVariableRepository variables,
    IDeviceRepository devices,
    ILogger<RestApiHost> logger,
    IStorageRuntime? storage = null) : BackgroundService
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,

        // Acentos e "·" saem legíveis; caracteres sensíveis em HTML (<, >, &, ') continuam escapados.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    private static readonly string Version = typeof(RestApiHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    private static readonly string[] Endpoints =
    [
        "GET /api/v1/status", "GET /api/v1/devices", "GET /api/v1/variables[?device={id}]", "GET /api/v1/variables/{id}", "GET /api/v1/history/{id}?from=&to=&limit=",
    ];

    private RestApiSettings _current = new();
    private WebApplication? _app;
    private (int Port, bool Remote)? _listening;
    private DateTimeOffset _retryAfter;
    private long _rejected;
    private DateTimeOffset _lastRejectLog;

    /// <summary>Intervalo de conferência da configuração (menor nos testes).</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Endereço em que a API está atendendo agora (null = desligada).</summary>
    public string? ListeningOn => _listening is { } l ? $"http://{(l.Remote ? "0.0.0.0" : "127.0.0.1")}:{l.Port}/api/v1" : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ApplyAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await StopAppAsync().ConfigureAwait(false);
        }
    }

    private async Task ApplyAsync(CancellationToken ct)
    {
        RestApiSettings config;
        try
        {
            config = RestApiSettings.Read(await settings.GetAsync(RestApiSettings.SettingsKey, ct).ConfigureAwait(false));
        }
        catch (JsonException ex)
        {
            LogBadSettings(logger, ex.Message);
            config = new RestApiSettings();
        }

        Volatile.Write(ref _current, config);
        (int, bool)? wanted = config.Enabled && config.HasToken ? (config.Port, config.AllowRemote) : null;
        if (wanted == _listening && (_app is not null || wanted is null))
        {
            return;
        }

        await StopAppAsync().ConfigureAwait(false);
        if (wanted is not { } target || DateTimeOffset.UtcNow < _retryAfter)
        {
            return;
        }

        try
        {
            _app = Build(target.Item1, target.Item2);
            await _app.StartAsync(ct).ConfigureAwait(false);
            _listening = target;
            LogStarted(logger, ListeningOn!);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            // Porta ocupada ou sem permissão: registra e tenta de novo daqui a 30 s, sem derrubar o serviço.
            LogStartFailed(logger, target.Item1, ex.Message);
            await StopAppAsync().ConfigureAwait(false);
            _retryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
        }
    }

    private async Task StopAppAsync()
    {
        if (_app is null)
        {
            _listening = null;
            return;
        }

        var app = _app;
        _app = null;
        var wasListening = _listening is not null;
        try
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);

            // Só depois que o Kestrel fechou a porta: quem consulta ListeningOn não vê "desligada" antes da hora.
            _listening = null;
        }

        if (wasListening)
        {
            LogStopped(logger);
        }
    }

    private WebApplication Build(int port, bool remote)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ApplicationName = "CodeControl.DataHub.Api" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = 1024;
            if (remote)
            {
                o.ListenAnyIP(port);
            }
            else
            {
                o.ListenLocalhost(port);
            }
        });

        var app = builder.Build();
        app.Use(AuthorizeAsync);
        app.MapGet("/health", () => Results.Json(new { status = "ok" }, Json));
        var api = app.MapGroup("/api/v1");
        api.MapGet("/", () => Results.Json(new
        {
            product = "CodeControl DataHub",
            version = Version,
            endpoints = Endpoints,
        }, Json));
        api.MapGet("/status", StatusAsync);
        api.MapGet("/devices", DevicesAsync);
        api.MapGet("/variables", (Guid? device, CancellationToken ct) => VariablesAsync(device, null, ct));
        api.MapGet("/variables/{id:guid}", (Guid id, CancellationToken ct) => VariablesAsync(null, id, ct));
        api.MapGet("/history/{id:guid}", HistoryAsync);
        return app;
    }

    private async Task AuthorizeAsync(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : context.Request.Headers["X-Api-Key"].ToString().Trim();
        if (!Volatile.Read(ref _current).Accepts(token))
        {
            var count = Interlocked.Increment(ref _rejected);
            var now = DateTimeOffset.UtcNow;
            if (now - _lastRejectLog > TimeSpan.FromSeconds(30))
            {
                _lastRejectLog = now;
                LogRejected(logger, context.Connection.RemoteIpAddress?.ToString() ?? "?", count);
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.Response.WriteAsJsonAsync(new { error = "Token de acesso ausente ou inválido. Envie Authorization: Bearer <token>." }, Json).ConfigureAwait(false);
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            await context.Response.WriteAsJsonAsync(new { error = "A API é somente leitura." }, Json).ConfigureAwait(false);
            return;
        }

        await next().ConfigureAwait(false);
    }

    private async Task<IResult> StatusAsync(CancellationToken ct)
    {
        var stats = runtime.GetStatistics();
        var deviceList = await devices.ListAsync(ct).ConfigureAwait(false);
        var variableList = await variables.ListAsync(ct).ConfigureAwait(false);
        return Results.Json(new
        {
            product = "CodeControl DataHub",
            version = Version,
            host = runtime.HostDescription,
            serverTime = DateTimeOffset.UtcNow,
            acquisition = stats.State,
            startedAt = stats.StartedAt,
            readsPerSecond = Math.Round(stats.ReadsPerSecond, 1),
            totalReads = stats.TotalReads,
            totalErrors = stats.TotalErrors,
            droppedSamples = stats.DroppedSamples,
            devices = deviceList.Count,
            variables = variableList.Count,
            uptimeSeconds = (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds,
        }, Json);
    }

    private async Task<IResult> DevicesAsync(CancellationToken ct)
    {
        var statuses = runtime.GetDeviceStatuses().ToDictionary(s => s.DeviceId);
        var list = await devices.ListAsync(ct).ConfigureAwait(false);
        return Results.Json(list.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).Select(d =>
        {
            var status = statuses.GetValueOrDefault(d.Id);
            return new
            {
                id = d.Id,
                name = d.Name,
                group = d.Group,
                protocol = d.Protocol,
                enabled = d.Enabled,
                state = status?.State.ToString() ?? (d.Enabled ? "NotStarted" : "Disabled"),
                endpoint = status?.Endpoint,
                lastCommunication = status?.LastCommunication,
                lastResponseTimeMs = status?.LastResponseTimeMs,
                successRate = status is null ? (double?)null : Math.Round(status.SuccessRate, 2),
                lastError = status?.LastError,
            };
        }), Json);
    }

    private async Task<IResult> VariablesAsync(Guid? device, Guid? id, CancellationToken ct)
    {
        var snapshots = runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId);
        var names = (await devices.ListAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id, d => d.Name);
        var list = await variables.ListAsync(ct).ConfigureAwait(false);
        var rows = list
            .Where(v => (device is null || v.DeviceId == device) && (id is null || v.Id == id))
            .OrderBy(v => names.GetValueOrDefault(v.DeviceId), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(v =>
            {
                var snapshot = snapshots.GetValueOrDefault(v.Id);
                return new VariableDto(
                    v.Id,
                    v.Name,
                    v.DeviceId,
                    names.GetValueOrDefault(v.DeviceId),
                    v.Group,
                    v.Unit,
                    v.DataType.ToString(),
                    ToJson(snapshot?.Value ?? VariableValue.None),
                    snapshot?.Quality.ToString() ?? (v.Enabled ? "Bad" : "Disabled"),
                    snapshot?.Timestamp,
                    v.AllowWrite);
            })
            .ToList();
        if (id is not null)
        {
            return rows.Count == 0 ? Results.Json(new { error = "Variável não encontrada." }, Json, statusCode: 404) : Results.Json(rows[0], Json);
        }

        return Results.Json(rows, Json);
    }

    private async Task<IResult> HistoryAsync(Guid id, DateTimeOffset? from, DateTimeOffset? to, int? limit, CancellationToken ct)
    {
        if (storage is null)
        {
            return Results.Json(new { error = "Histórico indisponível neste serviço." }, Json, statusCode: 503);
        }

        var end = to ?? DateTimeOffset.UtcNow;
        var start = from ?? end.AddHours(-1);
        if (start >= end || end - start > TimeSpan.FromDays(31))
        {
            return Results.Json(new { error = "Período inválido: from deve ser anterior a to, em até 31 dias." }, Json, statusCode: 400);
        }

        var page = await storage.ReadHistoryAsync(new HistoryRawRequest([id], start, end, Limit: Math.Clamp(limit ?? 1000, 1, 10_000)), ct).ConfigureAwait(false);
        if (page.Error is not null)
        {
            return Results.Json(new { error = page.Error }, Json, statusCode: 500);
        }

        return Results.Json(new
        {
            variableId = id,
            from = start,
            to = end,
            hasMore = page.HasMore,
            rows = page.Rows.Select(r => new { t = DateTimeOffset.FromUnixTimeMilliseconds(r.T), value = (object?)r.Number ?? r.Text, quality = r.Quality }),
        }, Json);
    }

    private static object? ToJson(VariableValue value) => value.Kind switch
    {
        ValueKind.Number => double.IsFinite(value.Number) ? value.Number : null,
        ValueKind.Boolean => value.Boolean,
        ValueKind.Text => value.Text,
        ValueKind.DateTime => value.DateTime,
        _ => null,
    };

    private sealed record VariableDto(
        Guid Id,
        string Name,
        Guid DeviceId,
        string? Device,
        string? Group,
        string? Unit,
        string DataType,
        object? Value,
        string Quality,
        DateTimeOffset? Timestamp,
        bool Writable);

    [LoggerMessage(Level = LogLevel.Information, Message = "API REST atendendo em {Address}.")]
    private static partial void LogStarted(ILogger logger, string address);

    [LoggerMessage(Level = LogLevel.Information, Message = "API REST desligada.")]
    private static partial void LogStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Não foi possível abrir a API REST na porta {Port}: {Reason}. Nova tentativa em 30 s.")]
    private static partial void LogStartFailed(ILogger logger, int port, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "API REST: pedido sem token válido de {RemoteAddress} ({Count} recusado(s) desde o início).")]
    private static partial void LogRejected(ILogger logger, string remoteAddress, long count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Configuração da API REST corrompida ({Reason}); API desligada.")]
    private static partial void LogBadSettings(ILogger logger, string reason);
}
