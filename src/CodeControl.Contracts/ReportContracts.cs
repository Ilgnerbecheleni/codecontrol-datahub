namespace CodeControl.Contracts;

/// <summary>Uma geração de relatório (programada ou manual), com o arquivo e o envio por e-mail.</summary>
public sealed record ReportRun(
    long Id,
    Guid ReportId,
    string ReportName,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    bool Success,
    string Trigger,
    DateTimeOffset From,
    DateTimeOffset To,
    string? FilePath,
    long FileBytes,
    string? Error,
    bool Emailed);

/// <summary>Próxima geração de cada relatório, calculada pelo motor.</summary>
public sealed record ReportSchedule(Guid ReportId, DateTimeOffset? NextRun, DateTimeOffset? LastRun, bool? LastSuccess);

public sealed record ReportStatus(bool Running, string Directory, IReadOnlyList<ReportSchedule> Schedules, string? LastError);

/// <summary>Relatórios atendidos pelo motor. No modo integrado é o próprio módulo; no modo serviço chega pelo pipe.</summary>
public interface IReportRuntime
{
    Task<ReportStatus> GetStatusAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ReportRun>> GetRunsAsync(int max, CancellationToken ct = default);

    /// <summary>Gera agora (fora do horário), com o período do relatório calculado a partir deste instante.</summary>
    Task<ReportRun> RunNowAsync(Guid reportId, string user, CancellationToken ct = default);
}

/// <summary>Fila de envio de e-mails do módulo de alarmes, usada também pelos relatórios (anexo).</summary>
public interface INotificationQueue
{
    /// <summary>Coloca um e-mail na fila para os destinatários do grupo. Falso se o grupo não existir ou estiver inativo.</summary>
    Task<bool> EnqueueEmailAsync(Guid groupId, string subject, string body, string? attachmentPath, CancellationToken ct = default);
}
