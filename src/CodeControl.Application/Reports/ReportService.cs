using CodeControl.Application.Security;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Reports;
using CodeControl.Core.Users;

namespace CodeControl.Application.Reports;

/// <summary>
/// Cadastro de relatórios programados (seção 22). Cadastrar exige "Cadastrar relatórios programados"; gerar agora
/// exige "Exportar dados" (conferido de novo no serviço). O motor relê o cadastro sozinho: a aquisição não é recarregada.
/// </summary>
public sealed class ReportService(
    IReportRepository reports,
    IVariableRepository variables,
    INotificationGroupRepository groups,
    IReportRuntime runtime,
    IAuditRepository audit,
    IUserSession session,
    TimeProvider clock,
    Core.Licensing.ILicenseProvider? licenses = null)
{
    /// <summary>Algum relatório foi criado, alterado, excluído ou gerado (as telas abertas recarregam).</summary>
    public event EventHandler? Changed;

    public bool CanManage => session.Can(Permission.ManageReports);

    public bool CanRun => session.Can(Permission.ExportData);

    public Task<IReadOnlyList<ReportDefinition>> ListAsync(CancellationToken ct = default) => reports.ListAsync(ct);

    public Task<ReportDefinition?> GetAsync(Guid id, CancellationToken ct = default) => reports.GetAsync(id, ct);

    public Task<ReportStatus> GetStatusAsync(CancellationToken ct = default) => runtime.GetStatusAsync(ct);

    public Task<IReadOnlyList<ReportRun>> GetRunsAsync(int max = 200, CancellationToken ct = default) => runtime.GetRunsAsync(max, ct);

    public async Task<Result<ReportDefinition>> SaveAsync(ReportDefinition report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        var auth = session.Require(Permission.ManageReports);
        if (auth.IsFailure)
        {
            return Result<ReportDefinition>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.FeatureAsync(licenses, Core.Licensing.LicenseFeature.Reports, ct) is { } licenseError)
        {
            return Result<ReportDefinition>.Failure(licenseError);
        }

        report.Name = report.Name?.Trim() ?? string.Empty;
        report.Description = string.IsNullOrWhiteSpace(report.Description) ? null : report.Description.Trim();
        report.VariableIds = [.. report.VariableIds.Distinct()];
        var errors = report.Validate().ToList();
        var existing = await reports.GetAsync(report.Id, ct);
        if (report.Name.Length > 0 && await reports.NameExistsAsync(report.Name, existing is null ? null : report.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(ReportDefinition.Name), $"Já existe um relatório chamado \"{report.Name}\"."));
        }

        var known = (await variables.ListAsync(ct)).Where(v => v.StoreHistory).Select(v => v.Id).ToHashSet();
        if (report.VariableIds.Any(id => !known.Contains(id)))
        {
            errors.Add(Error.Validation(nameof(ReportDefinition.VariableIds), "Uma das variáveis não existe mais ou não grava histórico."));
        }

        if (report.NotificationGroupId is { } g && await groups.GetAsync(g, ct) is null)
        {
            errors.Add(Error.Validation(nameof(ReportDefinition.NotificationGroupId), "O grupo de notificação escolhido não existe mais."));
        }

        if (errors.Count > 0)
        {
            return Result<ReportDefinition>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        report.UpdatedAt = now;
        if (existing is null)
        {
            report.CreatedAt = now;
            await reports.AddAsync(report, ct);
        }
        else
        {
            report.CreatedAt = existing.CreatedAt;
            await reports.UpdateAsync(report, ct);
        }

        await AuditAsync(existing is null ? "Criar relatório" : "Alterar relatório", report.Id, $"{report.Name} · {report.VariableIds.Count} variável(is) · {ReportDefinition.FormatName(report.Format)} · {report.DescribeSchedule()}", ct);
        Changed?.Invoke(this, EventArgs.Empty);
        return report;
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageReports);
        if (auth.IsFailure)
        {
            return auth;
        }

        var report = await reports.GetAsync(id, ct);
        if (report is null)
        {
            return Error.NotFound("report.notFound", "Relatório não encontrado.");
        }

        // Os arquivos já gerados ficam na pasta (não são apagados junto com o cadastro).
        await reports.DeleteAsync(id, ct);
        await AuditAsync("Excluir relatório", id, report.Name, ct);
        Changed?.Invoke(this, EventArgs.Empty);
        return Result.Success();
    }

    public async Task<Result<ReportRun>> RunNowAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ExportData);
        if (auth.IsFailure)
        {
            return Result<ReportRun>.Failure(auth.Errors);
        }

        var report = await reports.GetAsync(id, ct);
        if (report is null)
        {
            return Error.NotFound("report.notFound", "Relatório não encontrado.");
        }

        var run = await runtime.RunNowAsync(id, session.Current!.UserName, ct);
        await AuditAsync("Gerar relatório", id, run.Success ? $"{report.Name} · {Path.GetFileName(run.FilePath)}" : $"{report.Name} · falhou: {run.Error}", ct);
        Changed?.Invoke(this, EventArgs.Empty);
        return run;
    }

    private Task AuditAsync(string action, Guid id, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, "Relatório", id.ToString(), details), ct);
}
