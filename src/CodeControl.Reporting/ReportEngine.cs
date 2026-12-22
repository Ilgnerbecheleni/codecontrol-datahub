using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Reports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodeControl.Reporting;

public sealed class ReportOptions
{
    /// <summary>Pasta dos arquivos gerados (subpastas ano/mês) e do reports.db.</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>Fuso dos horários programados e dos períodos ("ontem", "mês anterior"). Padrão: o do computador.</summary>
    public TimeZoneInfo? TimeZone { get; set; }

    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gerações perdidas retomadas por relatório quando o serviço volta (as mais antigas são registradas como perdidas).</summary>
    public int MaxCatchUp { get; set; } = 3;
}

/// <summary>
/// Motor dos relatórios programados (seção 22). Roda junto do motor de aquisição: no serviço do Windows ou no modo
/// integrado. A cada <see cref="ReportOptions.CheckInterval"/> relê o cadastro (não precisa recarregar a aquisição
/// quando um relatório muda) e gera o que venceu. Uma geração por vez; cada uma fica registrada em reports.db.
/// </summary>
public sealed partial class ReportEngine : IHostedService, IReportRuntime, IDisposable
{
    private readonly IReportRepository _reports;
    private readonly ReportGenerator _generator;
    private readonly ReportDatabase _db;
    private readonly INotificationQueue? _mail;
    private readonly ReportOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ReportEngine> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Uma passada do agendador por vez: duas passadas simultâneas (laço + chamada externa) veriam o mesmo horário
    // pendente antes de SetLastSlot e gerariam o relatório duas vezes.
    private readonly SemaphoreSlim _scheduleGate = new(1, 1);
    private readonly TimeZoneInfo _zone;
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private string? _lastError;

    public ReportEngine(
        IReportRepository reports, ReportGenerator generator, ReportDatabase db, INotificationQueue? mail, ReportOptions options, TimeProvider time, ILogger<ReportEngine> logger)
    {
        _reports = reports;
        _generator = generator;
        _db = db;
        _mail = mail;
        _options = options;
        _time = time;
        _logger = logger;
        _zone = options.TimeZone ?? TimeZoneInfo.Local;
    }

    public string FilesDirectory => _options.Directory;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _db.Initialize();
        _db.CloseInterrupted(_time.GetUtcNow());
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _loop = Task.Run(() => LoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            await loop.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Dispose()
    {
        _stop?.Dispose();
        _gate.Dispose();
        _scheduleGate.Dispose();
    }

    public async Task<ReportStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var last = _db.LastByReport();
        var schedules = (await _reports.ListAsync(ct).ConfigureAwait(false))
            .Select(r => new ReportSchedule(
                r.Id,
                ReportPlanner.NextRun(r, now, _zone),
                last.TryGetValue(r.Id, out var l) ? l.At : null,
                last.TryGetValue(r.Id, out var s) ? s.Success : null))
            .ToList();
        return new ReportStatus(_loop is { IsCompleted: false }, _options.Directory, schedules, _lastError);
    }

    public Task<IReadOnlyList<ReportRun>> GetRunsAsync(int max, CancellationToken ct = default) => Task.FromResult(_db.Recent(Math.Clamp(max, 1, 1000)));

    public async Task<ReportRun> RunNowAsync(Guid reportId, string user, CancellationToken ct = default)
    {
        var report = await _reports.GetAsync(reportId, ct).ConfigureAwait(false)
                     ?? throw new InvalidDataException("Relatório não encontrado. Ele pode ter sido excluído.");
        return await RunAsync(report, _time.GetUtcNow(), $"Manual ({user})", ct).ConfigureAwait(false);
    }

    /// <summary>Uma passada do agendador (pública para os testes). Devolve quantas gerações foram feitas.</summary>
    public async Task<int> CheckScheduleAsync(CancellationToken ct)
    {
        await _scheduleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await CheckScheduleCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _scheduleGate.Release();
        }
    }

    private async Task<int> CheckScheduleCoreAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var done = 0;
        foreach (var report in await _reports.ListAsync(ct).ConfigureAwait(false))
        {
            if (!report.Enabled || report.Schedule == ReportScheduleKind.Manual)
            {
                continue;
            }

            // Base: o último horário já atendido; para relatório novo ou sem registro, a última alteração do cadastro.
            var baseline = _db.LastSlot(report.Id) is { } slot && slot >= report.UpdatedAt ? slot : report.UpdatedAt;
            var due = new List<DateTimeOffset>();
            for (var next = ReportPlanner.NextRun(report, baseline, _zone); next is { } n && n <= now && due.Count < 400; next = ReportPlanner.NextRun(report, n, _zone))
            {
                due.Add(n);
            }

            if (due.Count == 0)
            {
                continue;
            }

            var skipped = due.Count - _options.MaxCatchUp;
            if (skipped > 0)
            {
                LogSkipped(_logger, report.Name, skipped);
            }

            foreach (var at in due.Skip(Math.Max(0, skipped)))
            {
                ct.ThrowIfCancellationRequested();
                await RunAsync(report, at, at < now - TimeSpan.FromMinutes(5) ? "Programado (atrasado)" : "Programado", ct).ConfigureAwait(false);
                _db.SetLastSlot(report.Id, at);
                done++;
            }
        }

        return done;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckScheduleAsync(ct).ConfigureAwait(false);
                _lastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                LogLoopFailed(_logger, ex);
            }

            try
            {
                await Task.Delay(_options.CheckInterval, _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<ReportRun> RunAsync(ReportDefinition report, DateTimeOffset at, string trigger, CancellationToken ct)
    {
        var (from, to) = ReportPlanner.Range(report.Period, at, _zone);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var started = _time.GetUtcNow();
            var runId = _db.Start(report.Id, report.Name, trigger, started, from, to);
            var local = TimeZoneInfo.ConvertTime(at, _zone);
            var path = Path.Combine(_options.Directory, local.ToString("yyyy", CultureInfo.InvariantCulture), local.ToString("MM", CultureInfo.InvariantCulture), ReportPlanner.FileName(report, at, _zone));
            path = Unique(path);
            GeneratedReport result;
            try
            {
                result = await _generator.GenerateAsync(report, from, to, path, _zone, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TimeoutException)
            {
                result = new GeneratedReport(false, null, 0, $"Falha ao gerar: {ex.Message}", 0, 0);
            }

            var emailed = false;
            string? error = result.Error;
            if (result.Success && report.NotificationGroupId is { } group)
            {
                if (_mail is null)
                {
                    error = "Arquivo gerado, mas o envio por e-mail não está disponível neste motor.";
                }
                else
                {
                    var body = string.Join(
                        Environment.NewLine,
                        $"Relatório: {report.Name}",
                        $"Período: {TimeZoneInfo.ConvertTime(from, _zone):dd/MM/yyyy HH:mm} até {TimeZoneInfo.ConvertTime(to, _zone):dd/MM/yyyy HH:mm}",
                        $"Arquivo: {Path.GetFileName(result.FilePath)}",
                        string.Empty,
                        $"— CodeControl DataHub ({Environment.MachineName})");
                    emailed = await _mail.EnqueueEmailAsync(group, $"Relatório: {report.Name}", body, result.FilePath, ct).ConfigureAwait(false);
                    if (!emailed)
                    {
                        error = "Arquivo gerado, mas o grupo de notificação não existe, está desativado ou não tem destinatários.";
                    }
                }
            }

            _db.Finish(runId, _time.GetUtcNow(), result.Success, result.FilePath, result.Bytes, error, emailed);
            if (result.Success)
            {
                LogGenerated(_logger, report.Name, result.FilePath!, trigger);
            }
            else
            {
                LogFailed(_logger, report.Name, result.Error ?? "?");
            }

            ApplyRetention(report);
            return _db.Get(runId)!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Remove arquivos deste relatório que passaram do prazo de guarda. Só os que o próprio motor criou.</summary>
    private void ApplyRetention(ReportDefinition report)
    {
        if (report.KeepDays <= 0)
        {
            return;
        }

        var root = Path.GetFullPath(_options.Directory) + Path.DirectorySeparatorChar;
        foreach (var (id, file) in _db.ExpiredFiles(report.Id, _time.GetUtcNow() - TimeSpan.FromDays(report.KeepDays)))
        {
            try
            {
                var full = Path.GetFullPath(file);
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                {
                    File.Delete(full);
                }

                _db.MarkRemoved(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogRetentionFailed(_logger, file, ex.Message);
            }
        }

        _db.Prune();
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Relatório \"{Name}\" gerado em {Path} ({Trigger}).")]
    private static partial void LogGenerated(ILogger logger, string name, string path, string trigger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Relatório \"{Name}\" não foi gerado: {Error}")]
    private static partial void LogFailed(ILogger logger, string name, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Relatório \"{Name}\": {Count} geração(ões) programada(s) perdida(s) enquanto o serviço estava parado não serão refeitas (só as mais recentes).")]
    private static partial void LogSkipped(ILogger logger, string name, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha no agendador de relatórios.")]
    private static partial void LogLoopFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Não foi possível remover o relatório antigo {Path}: {Error}")]
    private static partial void LogRetentionFailed(ILogger logger, string path, string error);
}
