using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;

namespace CodeControl.Infrastructure.Ipc;

/// <summary><see cref="IAlarmRuntime"/> atendido pelo serviço do Windows, pelo mesmo pipe do motor.</summary>
public sealed class PipeAlarmRuntime(PipeRuntimeClient client) : IAlarmRuntime
{
    public async Task<AlarmSummary> GetSummaryAsync(CancellationToken ct = default) =>
        (await Send(new AlarmRequest(AlarmOperation.Summary), ct).ConfigureAwait(false)).Summary ?? throw new InvalidDataException("Resposta sem resumo de alarmes.");

    public async Task<IReadOnlyList<ActiveAlarm>> GetActiveAsync(CancellationToken ct = default) =>
        (await Send(new AlarmRequest(AlarmOperation.Active), ct).ConfigureAwait(false)).Active ?? [];

    public async Task<AlarmOperationResult> AcknowledgeAsync(Guid? alarmId, string user, string? comment, CancellationToken ct = default) =>
        Result(await Send(new AlarmRequest(AlarmOperation.Acknowledge, alarmId, comment), ct).ConfigureAwait(false));

    public async Task<AlarmEventPage> QueryEventsAsync(AlarmEventQuery query, CancellationToken ct = default) =>
        (await Send(new AlarmRequest(AlarmOperation.Events, Query: query), ct).ConfigureAwait(false)).Events ?? throw new InvalidDataException("Resposta sem eventos.");

    public async Task<IReadOnlyList<NotificationRecord>> GetNotificationsAsync(int max, CancellationToken ct = default) =>
        (await Send(new AlarmRequest(AlarmOperation.Notifications, Max: max), ct).ConfigureAwait(false)).Notifications ?? [];

    public async Task<AlarmOperationResult> SendTestEmailAsync(string recipient, string user, CancellationToken ct = default) =>
        Result(await Send(new AlarmRequest(AlarmOperation.TestEmail, Recipient: recipient), ct).ConfigureAwait(false));

    public async Task<AlarmOperationResult> RetryFailedNotificationsAsync(string user, CancellationToken ct = default) =>
        Result(await Send(new AlarmRequest(AlarmOperation.RetryNotifications), ct).ConfigureAwait(false));

    private Task<AlarmResponse> Send(AlarmRequest request, CancellationToken ct) => client.SendAlarmsAsync(request, ct);

    private static AlarmOperationResult Result(AlarmResponse response) => response.Result ?? throw new InvalidDataException("Resposta sem resultado.");
}
