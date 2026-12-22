using CodeControl.Contracts;
using CodeControl.Core.Alarms;
using Microsoft.Extensions.Logging;

namespace CodeControl.Alarms;

/// <summary>
/// Esvazia a fila de notificações (seção 23): envia, registra cada tentativa e reprocessa falhas temporárias com
/// espera crescente. Falha definitiva (senha recusada, endereço rejeitado) para de tentar e fica visível na tela,
/// onde pode ser recolocada na fila. O limite por hora só adia: nenhuma notificação é descartada.
/// </summary>
public sealed partial class NotificationDispatcher(
    EventDatabase db,
    IEnumerable<INotificationChannel> channels,
    SmtpSettingsProvider smtp,
    TimeProvider clock,
    ILogger<NotificationDispatcher> logger) : IDisposable
{
    public const int MaxAttempts = 10;

    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)];

    private readonly Dictionary<string, INotificationChannel> _channels = channels.ToDictionary(c => c.Name, StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    public string? LastError { get; private set; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    public void Dispose()
    {
        _wake.Dispose();
        _sendGate.Dispose();
    }

    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
                LogLoopFailed(logger, ex);
            }

            try
            {
                await _wake.WaitAsync(PollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Uma passada pela fila. Retorna quantos itens foram tentados.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            var due = db.DuePending(now, 20);
            if (due.Count == 0)
            {
                return 0;
            }

            var settings = await smtp.GetAsync(ct).ConfigureAwait(false);
            var sentLastHour = db.CountSentSince(now.AddHours(-1));
            var tried = 0;
            foreach (var item in due)
            {
                if (item.Channel == EmailChannel.ChannelName && sentLastHour >= settings.MaxPerHour)
                {
                    db.Postpone(item.Id, now.AddMinutes(5));
                    LogHourlyLimit(logger, settings.MaxPerHour);
                    continue;
                }

                if (!_channels.TryGetValue(item.Channel, out var channel))
                {
                    db.RecordAttempt(item.Id, now, false, $"Canal de notificação desconhecido: {item.Channel}.", NotificationStatus.Failed, null);
                    continue;
                }

                tried++;
                var recipients = EmailAddress.Split(item.Recipients);
                var result = await channel.SendAsync(recipients, item.Subject, item.Body, item.AttachmentPath, ct).ConfigureAwait(false);
                now = clock.GetUtcNow();
                if (result.Success)
                {
                    db.RecordAttempt(item.Id, now, true, null, NotificationStatus.Sent, null);
                    sentLastHour++;
                    LastError = null;
                    LogSent(logger, item.Id, item.Recipients);
                    continue;
                }

                var attempts = (int)item.Attempts + 1;
                var retry = result.Transient && attempts < MaxAttempts;
                var next = retry ? now + Backoff[Math.Min(attempts - 1, Backoff.Length - 1)] : (DateTimeOffset?)null;
                db.RecordAttempt(item.Id, now, false, result.Error, retry ? NotificationStatus.Pending : NotificationStatus.Failed, next);
                LastError = result.Error;
                LogFailed(logger, item.Id, attempts, retry ? "nova tentativa agendada" : "sem novas tentativas", result.Error ?? "?");
            }

            return tried;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Envio imediato do e-mail de teste; fica registrado na lista de envios como qualquer notificação.</summary>
    public async Task<AlarmOperationResult> SendTestAsync(string recipient, string user, CancellationToken ct)
    {
        if (!EmailAddress.IsValid(recipient))
        {
            return new AlarmOperationResult(false, "Informe um endereço de e-mail válido para o teste.");
        }

        if (!_channels.TryGetValue(EmailChannel.ChannelName, out var channel))
        {
            return new AlarmOperationResult(false, "O canal de e-mail não está disponível neste motor.");
        }

        var now = clock.GetUtcNow();
        var subject = "Teste de notificação — CodeControl DataHub";
        var body = $"Este é um e-mail de teste enviado por {user} em {now.ToLocalTime():dd/MM/yyyy HH:mm:ss}.{Environment.NewLine}" +
                   $"Se você recebeu esta mensagem, as notificações de alarme por e-mail estão funcionando.{Environment.NewLine}{Environment.NewLine}— CodeControl DataHub ({Environment.MachineName})";
        long id;
        using (var c = db.Open())
        {
            id = EventDatabase.Enqueue(c, null, EmailChannel.ChannelName, recipient, subject, body, now);
            Dapper.SqlMapper.Execute(c, "UPDATE Outbox SET NextAttemptUtc = NULL WHERE Id = @id;", new { id });
        }

        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await channel.SendAsync([recipient], subject, body, null, ct).ConfigureAwait(false);
            db.RecordAttempt(id, clock.GetUtcNow(), result.Success, result.Error, result.Success ? NotificationStatus.Sent : NotificationStatus.Failed, null);
            LogTest(logger, user, result.Success ? "enviado" : "falhou");
            return result.Success
                ? new AlarmOperationResult(true, $"E-mail de teste enviado para {recipient}.")
                : new AlarmOperationResult(false, result.Error ?? "Falha no envio.");
        }
        finally
        {
            _sendGate.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Notificação {Id} enviada para {Recipients}.")]
    private static partial void LogSent(ILogger logger, long id, string recipients);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notificação {Id} falhou (tentativa {Attempt}, {Next}): {Error}")]
    private static partial void LogFailed(ILogger logger, long id, int attempt, string next, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Limite de {Max} e-mails por hora atingido: envios adiados (nada é descartado).")]
    private static partial void LogHourlyLimit(ILogger logger, int max);

    [LoggerMessage(Level = LogLevel.Information, Message = "E-mail de teste pedido por {User}: {Result}.")]
    private static partial void LogTest(ILogger logger, string user, string result);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha no envio da fila de notificações.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);
}
