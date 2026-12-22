using CodeControl.Contracts;
using CodeControl.Core.Storage;
using CodeControl.Historian.Recording;
using Microsoft.Extensions.Logging;

namespace CodeControl.Historian.Local;

/// <summary>
/// Aplica a retenção e os limites do histórico local (seção 15), em ciclos curtos:
/// <list type="number">
/// <item>Retenção por variável (dias e quantidade máxima) — os limites individuais.</item>
/// <item>Retenção global em dias, para as variáveis sem retenção própria e para as tabelas personalizadas locais.</item>
/// <item>Proteções gerais (tamanho, registros e espaço livre em disco), que valem para todos: ao passar de uma,
/// aplica a ação escolhida (excluir antigos, arquivar e excluir, ou parar e alertar).</item>
/// <item>Devolve páginas livres ao disco e faz checkpoint do WAL; compactação completa na hora programada.</item>
/// </list>
/// </summary>
public sealed partial class RetentionService(HistoryDatabase db, HistoryMaintenance maintenance, HistoryRecorder recorder, TimeProvider clock, ILogger<RetentionService> logger) : IDisposable
{
    private const int MaxBatchesPerCycle = 40;
    private const long WalCheckpointBytes = 64L * 1024 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<StorageAlert> _alerts = [];
    private long _recordCount = -1;
    private DateOnly? _lastCompactionDay;

    public DateTimeOffset? LastCleanup { get; private set; }

    public long DeletedTotal { get; private set; }

    public long ArchivedTotal { get; private set; }

    public DateTimeOffset? LastCompaction { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Contagem do último ciclo mais o que foi gravado desde então (contar a tabela inteira a cada consulta seria caro).</summary>
    public long EstimatedRecords(long writtenSinceStart) => _recordCount < 0 ? -1 : Math.Max(0, _recordCount + writtenSinceStart - _writtenAtCount);

    private long _writtenAtCount;

    public IReadOnlyList<StorageAlert> Alerts
    {
        get
        {
            lock (_alerts)
            {
                return _alerts.ToList();
            }
        }
    }

    /// <summary>Um ciclo completo. Devolve quantos registros saíram do histórico (excluídos ou arquivados).</summary>
    public async Task<long> RunCycleAsync(StorageLimits limits, string archiveDirectory, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limits);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await CycleCoreAsync(limits, archiveDirectory, ct).ConfigureAwait(false);
            LastError = null;
            return removed;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            LastError = ex.Message;
            Alert("Erro", $"Limpeza do histórico falhou: {ex.Message}");
            LogCleanupFailed(logger, ex);
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CompactAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await maintenance.VacuumAsync(ct).ConfigureAwait(false);
            LastCompaction = clock.GetUtcNow();
            var sizeMb = db.FileStats().FileBytes / (1024 * 1024);
            LogCompacted(logger, sizeMb);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<long> CycleCoreAsync(StorageLimits limits, string archiveDirectory, CancellationToken ct)
    {
        var plan = recorder.Plan;
        var now = clock.GetUtcNow();
        var batch = limits.CleanupBatchSize;
        long removed = 0;

        // 1. Limites individuais.
        var ownRetention = new List<long>();
        foreach (var vp in plan.Variables.Values)
        {
            if (db.KeyOf(vp.Variable.Id) is not { } key)
            {
                continue;
            }

            if (vp.Settings.RetentionDays is { } days)
            {
                ownRetention.Add(key);
                removed += await maintenance.DeleteVariableOlderThanAsync(key, now.AddDays(-days), batch, ct).ConfigureAwait(false);
            }

            if (vp.Settings.MaxRecords is { } max)
            {
                removed += await maintenance.TrimVariableAsync(key, max, batch, ct).ConfigureAwait(false);
            }
        }

        // 2. Retenção global por tempo.
        if (limits.RetentionDays > 0)
        {
            var cutoff = now.AddDays(-limits.RetentionDays);
            removed += await maintenance.DeleteOlderThanAsync(cutoff, ownRetention, batch, ct).ConfigureAwait(false);
            foreach (var table in plan.AllTables.Where(t => t.Table.DestinationId is null))
            {
                try
                {
                    removed += await maintenance.DeleteCustomOlderThanAsync(table.Table.TableName, cutoff, batch, ct).ConfigureAwait(false);
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                {
                    // tabela ainda não criada: nada a limpar
                }
            }
        }

        // 3. Proteções gerais.
        _writtenAtCount = recorder.RecordsWritten;
        _recordCount = db.CountRecords();
        var violation = Violation(limits);
        var rounds = 0;
        while (violation is not null && limits.LimitAction != StorageLimitAction.StopAndAlert && rounds < MaxBatchesPerCycle)
        {
            // Limite por quantidade: remove só o excesso; por tamanho ou disco, um lote por vez até voltar ao limite.
            long take = limits.MaxRecords > 0 && _recordCount > limits.MaxRecords ? Math.Min(batch, _recordCount - limits.MaxRecords) : batch;
            var n = limits.LimitAction == StorageLimitAction.ArchiveThenDelete
                ? await maintenance.ArchiveOldestAsync(take, batch, archiveDirectory, ct).ConfigureAwait(false)
                : await maintenance.DeleteOldestAsync(take, batch, ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            if (limits.LimitAction == StorageLimitAction.ArchiveThenDelete)
            {
                ArchivedTotal += n;
            }

            removed += n;
            rounds++;
            maintenance.IncrementalVacuum();
            _recordCount = Math.Max(0, _recordCount - n);
            violation = Violation(limits);
        }

        if (violation is not null)
        {
            if (limits.LimitAction == StorageLimitAction.StopAndAlert)
            {
                if (recorder.BlockedReason is null)
                {
                    LogBlocked(logger, violation);
                }

                recorder.Block($"Histórico local parado: {violation}");
            }

            Alert(limits.NotifyAdministrator ? "Alerta ao administrador" : "Alerta", $"Limite do histórico local: {violation}.");
        }
        else if (recorder.BlockedReason is not null)
        {
            recorder.Block(null);
            LogUnblocked(logger);
        }

        // 4. Manutenção do arquivo.
        if (removed > 0)
        {
            maintenance.IncrementalVacuum();
            DeletedTotal += removed;
            LogCleaned(logger, removed);
        }

        var stats = db.FileStats();
        if (stats.WalBytes > WalCheckpointBytes)
        {
            maintenance.Checkpoint();
        }

        var localNow = now.ToLocalTime();
        if (limits.CompactionHour is { } hour && localNow.Hour == hour && _lastCompactionDay != DateOnly.FromDateTime(localNow.DateTime)
            && stats.FreePagesPercent >= limits.CompactionMinFreePercent)
        {
            _lastCompactionDay = DateOnly.FromDateTime(localNow.DateTime);
            await maintenance.VacuumAsync(ct).ConfigureAwait(false);
            LastCompaction = clock.GetUtcNow();
        }

        LastCleanup = now;
        return removed;
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Qual proteção geral está violada agora (nulo = nenhuma).</summary>
    private string? Violation(StorageLimits limits)
    {
        var stats = db.FileStats();
        if (limits.MaxSizeMb > 0 && stats.UsedBytes > limits.MaxSizeMb * 1024 * 1024)
        {
            return $"tamanho {stats.UsedBytes / (1024 * 1024)} MB acima do limite de {limits.MaxSizeMb} MB";
        }

        if (limits.MaxRecords > 0 && _recordCount > limits.MaxRecords)
        {
            return $"{_recordCount:N0} registros, acima do limite de {limits.MaxRecords:N0}";
        }

        if (limits.MinFreeDiskMb > 0 && FreeDiskBytes(db.DatabasePath) is { } free && free < limits.MinFreeDiskMb * 1024 * 1024)
        {
            return $"espaço livre em disco {free / (1024 * 1024)} MB, abaixo do mínimo de {limits.MinFreeDiskMb} MB";
        }

        return null;
    }

    public static long? FreeDiskBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Alert(string severity, string message)
    {
        lock (_alerts)
        {
            _alerts.RemoveAll(a => a.Message == message);
            _alerts.Add(new StorageAlert(clock.GetUtcNow(), severity, message));
            if (_alerts.Count > 20)
            {
                _alerts.RemoveAt(0);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Limpeza do histórico local: {Count} registro(s) removido(s).")]
    private static partial void LogCleaned(ILogger logger, long count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Limpeza do histórico local falhou.")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ALERTA: histórico local parado pelo limite global ({Reason}). Libere espaço ou ajuste os limites.")]
    private static partial void LogBlocked(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Histórico local voltou a gravar (dentro dos limites).")]
    private static partial void LogUnblocked(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Histórico local compactado: {SizeMb} MB.")]
    private static partial void LogCompacted(ILogger logger, long sizeMb);
}
