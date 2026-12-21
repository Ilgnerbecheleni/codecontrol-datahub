using CodeControl.Application.Security;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Mqtt;

/// <summary>Operações manuais de MQTT que mexem em sistemas externos: exigem permissão e ficam na auditoria.</summary>
public sealed class MqttOperationsService(IMqttRuntime mqtt, IAuditRepository audit, IUserSession session, TimeProvider clock)
{
    /// <summary>Publicação manual (MQTT Explorer). Pode acionar equipamentos: mesma permissão de escrever valores.</summary>
    public async Task<Result<MqttOperationResult>> PublishAsync(MqttPublishRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var auth = session.Require(Permission.WriteValues);
        if (auth.IsFailure)
        {
            return Result<MqttOperationResult>.Failure(auth.Errors);
        }

        var user = session.Current?.UserName ?? "?";
        var result = await mqtt.PublishAsync(request, user, ct);
        var size = System.Text.Encoding.UTF8.GetByteCount(request.Payload ?? string.Empty);
        await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), user, "Publicar MQTT", "MQTT", request.ConnectionId?.ToString(),
            $"{request.Topic} · {size} bytes · QoS {request.Qos}{(request.Retain ? " · retida" : string.Empty)} · {(request.ConnectionId is null ? "broker interno" : "broker externo")} · {(result.Success ? "publicada" : "falhou: " + result.Message)}"), ct);
        return result;
    }

    public async Task<Result<MqttOperationResult>> DisconnectClientAsync(string clientId, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            return Result<MqttOperationResult>.Failure(auth.Errors);
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            return Error.Validation("ClientId", "Selecione o cliente.");
        }

        var user = session.Current?.UserName ?? "?";
        var result = await mqtt.DisconnectClientAsync(clientId, user, ct);
        await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), user, "Desconectar cliente MQTT", "Broker MQTT", null,
            $"{clientId} · {(result.Success ? "desconectado" : "falhou: " + result.Message)}"), ct);
        return result;
    }
}
