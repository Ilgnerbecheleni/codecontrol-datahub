using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;

namespace CodeControl.Alarms;

/// <summary>
/// Fila de e-mails do módulo de alarmes aberta para outros módulos (relatórios). Usa o mesmo outbox persistente,
/// com novas tentativas e histórico em "Notificações": nada é enviado direto, sem registro.
/// </summary>
public sealed class EmailNotificationQueue(EventDatabase db, INotificationGroupRepository groups, NotificationDispatcher dispatcher, TimeProvider? time = null) : INotificationQueue
{
    public async Task<bool> EnqueueEmailAsync(Guid groupId, string subject, string body, string? attachmentPath, CancellationToken ct = default)
    {
        var group = await groups.GetAsync(groupId, ct).ConfigureAwait(false);
        if (group is null || !group.Enabled || group.Recipients.Count == 0)
        {
            return false;
        }

        db.Enqueue(EmailChannel.ChannelName, string.Join(", ", group.Recipients), MessageTemplate.SingleLine(subject), body, (time ?? TimeProvider.System).GetUtcNow(), attachmentPath);
        dispatcher.Wake();
        return true;
    }
}
