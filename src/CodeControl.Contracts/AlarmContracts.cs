using CodeControl.Core.Alarms;

namespace CodeControl.Contracts;

// Contratos de alarmes e notificações (etapa 7). O motor de alarmes roda junto da aquisição (serviço do Windows
// ou modo integrado): alarmes continuam sendo avaliados e notificados com a interface fechada.

/// <summary>Alarme na lista de ativos (inclui os normalizados que ainda aguardam reconhecimento).</summary>
public sealed record ActiveAlarm(
    Guid AlarmId,
    string Name,
    AlarmKind Kind,
    AlarmPriority Priority,
    AlarmState State,
    bool RequiresAcknowledgement,
    string Source,
    string Condition,
    string? Message,
    DateTimeOffset ActivatedAt,
    string? ValueAtActivation,
    string? CurrentValue,
    DateTimeOffset? NormalizedAt,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedBy);

/// <summary>Evento do histórico de alarmes (ativação, normalização ou reconhecimento).</summary>
public sealed record AlarmEventRecord(
    long Id,
    Guid AlarmId,
    string AlarmName,
    AlarmKind Kind,
    AlarmPriority Priority,
    AlarmEventType Type,
    DateTimeOffset Timestamp,
    string Source,
    string? Value,
    string? Limit,
    string? User,
    long? DurationMs,
    string? Message);

public sealed record AlarmEventQuery(
    DateTimeOffset From,
    DateTimeOffset To,
    AlarmPriority? MinPriority = null,
    AlarmEventType? Type = null,
    Guid? AlarmId = null,
    string? Search = null,
    int Max = 1000);

public sealed record AlarmEventPage(IReadOnlyList<AlarmEventRecord> Events, bool Truncated);

public enum NotificationStatus
{
    Pending,
    Sent,
    Failed,
}

/// <summary>Notificação na fila de envio (uma por evento e grupo), com as tentativas.</summary>
public sealed record NotificationRecord(
    long Id,
    DateTimeOffset CreatedAt,
    string Channel,
    string Recipients,
    string Subject,
    NotificationStatus Status,
    int Attempts,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? SentAt,
    string? LastError);

public sealed record AlarmSummary(
    bool Running,
    int Configured,
    int Enabled,
    int Active,
    int Unacknowledged,
    AlarmPriority? HighestUnacknowledged,
    int PendingNotifications,
    int FailedNotifications,
    long EventsStored,
    long DroppedSamples,
    string? LastError);

public sealed record AlarmOperationResult(bool Success, string Message, int Count = 0);

/// <summary>
/// Alarmes atendidos pelo motor. No modo integrado é o próprio módulo; no modo serviço chega pelo pipe.
/// Permissões e auditoria ficam na camada de aplicação, antes de chegar aqui.
/// </summary>
public interface IAlarmRuntime
{
    Task<AlarmSummary> GetSummaryAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ActiveAlarm>> GetActiveAsync(CancellationToken ct = default);

    /// <summary>Reconhece um alarme ou, com <paramref name="alarmId"/> nulo, todos os pendentes.</summary>
    Task<AlarmOperationResult> AcknowledgeAsync(Guid? alarmId, string user, string? comment, CancellationToken ct = default);

    Task<AlarmEventPage> QueryEventsAsync(AlarmEventQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<NotificationRecord>> GetNotificationsAsync(int max, CancellationToken ct = default);

    /// <summary>Envia agora um e-mail de teste com as configurações SMTP salvas.</summary>
    Task<AlarmOperationResult> SendTestEmailAsync(string recipient, string user, CancellationToken ct = default);

    /// <summary>Recoloca na fila as notificações que falharam.</summary>
    Task<AlarmOperationResult> RetryFailedNotificationsAsync(string user, CancellationToken ct = default);
}
