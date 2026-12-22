using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;

namespace CodeControl.Infrastructure.Ipc;

/// <summary><see cref="IReportRuntime"/> atendido pelo serviço do Windows, pelo mesmo pipe do motor.</summary>
public sealed class PipeReportRuntime(PipeRuntimeClient client) : IReportRuntime
{
    public async Task<ReportStatus> GetStatusAsync(CancellationToken ct = default) =>
        (await client.SendReportsAsync(new ReportRequest(ReportOperation.Status), ct).ConfigureAwait(false)).Status ?? throw new InvalidDataException("Resposta sem situação dos relatórios.");

    public async Task<IReadOnlyList<ReportRun>> GetRunsAsync(int max, CancellationToken ct = default) =>
        (await client.SendReportsAsync(new ReportRequest(ReportOperation.Runs, Max: max), ct).ConfigureAwait(false)).Runs ?? [];

    public async Task<ReportRun> RunNowAsync(Guid reportId, string user, CancellationToken ct = default) =>
        (await client.SendReportsAsync(new ReportRequest(ReportOperation.RunNow, reportId), ct).ConfigureAwait(false)).Run ?? throw new InvalidDataException("Resposta sem a geração.");
}
