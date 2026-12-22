using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Common;

namespace CodeControl.Core.Storage;

/// <summary>O que fazer quando o histórico local atinge um limite global (seção 15).</summary>
public enum StorageLimitAction
{
    /// <summary>Exclui os registros mais antigos, em lotes pequenos.</summary>
    DeleteOldest,

    /// <summary>Para de gravar o histórico local e mostra o alerta (os registros recusados são contados).</summary>
    StopAndAlert,

    /// <summary>Copia os registros antigos para um arquivo de arquivo, confere a cópia e só então exclui.</summary>
    ArchiveThenDelete,
}

/// <summary>
/// Limites globais do histórico local: proteção geral, acima dos limites individuais das variáveis.
/// Guardado em JSON na tabela Settings. Zero = sem limite naquele critério.
/// </summary>
public sealed record StorageLimits
{
    public const string SettingsKey = "storage.limits";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Tamanho máximo do history.db, em MB.</summary>
    public long MaxSizeMb { get; init; } = 5 * 1024;

    public long MaxRecords { get; init; }

    public int RetentionDays { get; init; } = 90;

    /// <summary>Espaço livre mínimo no disco do histórico, em MB.</summary>
    public long MinFreeDiskMb { get; init; } = 2 * 1024;

    public StorageLimitAction LimitAction { get; init; } = StorageLimitAction.DeleteOldest;

    /// <summary>Registra o alerta para o administrador. O envio por e-mail chega com as notificações (etapa 7).</summary>
    public bool NotifyAdministrator { get; init; } = true;

    /// <summary>
    /// Pasta do history.db e do buffer.db. Vazio = pasta de dados padrão. A mudança vale ao reiniciar o motor:
    /// os arquivos não são movidos automaticamente (nada é apagado).
    /// </summary>
    public string? Directory { get; init; }

    /// <summary>Hora local (0–23) da compactação programada; nulo = sem compactação automática.</summary>
    public int? CompactionHour { get; init; } = 3;

    /// <summary>Compacta só se as páginas livres passarem deste percentual do arquivo.</summary>
    public int CompactionMinFreePercent { get; init; } = 20;

    /// <summary>Registros excluídos por lote na limpeza (lotes pequenos não travam a gravação).</summary>
    public int CleanupBatchSize { get; init; } = 5_000;

    public static StorageLimits Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new StorageLimits() : JsonSerializer.Deserialize<StorageLimits>(json, Json) ?? new StorageLimits();

    public string Write() => JsonSerializer.Serialize(this, Json);

    public IEnumerable<Error> Validate()
    {
        if (MaxSizeMb is < 0 or > 10L * 1024 * 1024)
        {
            yield return Error.Validation(nameof(MaxSizeMb), "O limite de tamanho deve ficar entre 0 (sem limite) e 10 TB.");
        }
        else if (MaxSizeMb is > 0 and < 50)
        {
            yield return Error.Validation(nameof(MaxSizeMb), "O limite de tamanho deve ser de pelo menos 50 MB.");
        }

        if (MaxRecords is < 0 or (> 0 and < 10_000))
        {
            yield return Error.Validation(nameof(MaxRecords), "O limite de registros deve ser 0 (sem limite) ou pelo menos 10.000.");
        }

        if (RetentionDays is < 0 or > VariableStorageSettings.MaxRetentionDays)
        {
            yield return Error.Validation(nameof(RetentionDays), $"A retenção deve ficar entre 0 (sem limite) e {VariableStorageSettings.MaxRetentionDays} dias.");
        }

        if (MinFreeDiskMb < 0)
        {
            yield return Error.Validation(nameof(MinFreeDiskMb), "O espaço livre mínimo não pode ser negativo.");
        }

        if (CompactionHour is < 0 or > 23)
        {
            yield return Error.Validation(nameof(CompactionHour), "A hora da compactação deve ficar entre 0 e 23.");
        }

        if (CompactionMinFreePercent is < 1 or > 90)
        {
            yield return Error.Validation(nameof(CompactionMinFreePercent), "O percentual de páginas livres deve ficar entre 1 e 90 %.");
        }

        if (CleanupBatchSize is < 100 or > 100_000)
        {
            yield return Error.Validation(nameof(CleanupBatchSize), "O lote de limpeza deve ficar entre 100 e 100.000 registros.");
        }

        if (!string.IsNullOrWhiteSpace(Directory) && !Path.IsPathFullyQualified(Directory))
        {
            yield return Error.Validation(nameof(Directory), "Informe o caminho completo da pasta (ex.: D:\\DataHub\\Historico).");
        }
    }
}
