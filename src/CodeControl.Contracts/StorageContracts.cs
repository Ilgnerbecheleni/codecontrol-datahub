namespace CodeControl.Contracts;

// Contratos de armazenamento entre a interface e o motor (etapa 5). O histórico local, os bancos externos e o
// buffer offline rodam no motor (serviço ou modo integrado): a interface só consulta e pede operações.

public sealed record StorageAlert(DateTimeOffset Timestamp, string Severity, string Message);

/// <summary>Estado do histórico local (history.db).</summary>
public sealed record LocalHistoryStatus(
    string DatabasePath,
    long FileBytes,
    long UsedBytes,
    long WalBytes,
    double FreePagesPercent,
    long Records,
    DateTimeOffset? Oldest,
    DateTimeOffset? Newest,
    long FreeDiskBytes,
    long RecordsWritten,
    double RecordsPerSecond,
    long DroppedSamples,
    long RejectedRecords,
    string? BlockedReason,
    DateTimeOffset? LastCleanup,
    long DeletedByCleanup,
    long ArchivedRecords,
    DateTimeOffset? LastCompaction,
    string? LastError);

/// <summary>Estado de um destino externo e do seu buffer offline (seção 19).</summary>
public sealed record DestinationStatus(
    Guid DatabaseId,
    string Name,
    string Kind,
    string Endpoint,
    bool Enabled,
    bool Available,
    long Pending,
    long BufferCapacity,
    long BufferBytes,
    long Sent,
    long Discarded,
    DateTimeOffset? LastSync,
    DateTimeOffset? UnavailableSince,
    bool Recovering,
    string? LastError);

public sealed record StorageTableStatus(Guid TableId, string Name, string Destination, bool Enabled, long RowsWritten, DateTimeOffset? LastRow, string? LastError);

public sealed record StorageStatus(
    bool Running,
    LocalHistoryStatus Local,
    IReadOnlyList<DestinationStatus> Destinations,
    IReadOnlyList<StorageTableStatus> Tables,
    IReadOnlyList<StorageAlert> Alerts);

public enum StructureAction
{
    /// <summary>Tabela existe com todas as colunas esperadas.</summary>
    Ok,

    /// <summary>Tabela não existe: será criada.</summary>
    Create,

    /// <summary>Faltam colunas: serão acrescentadas. Colunas existentes nunca são alteradas nem removidas.</summary>
    AddColumns,

    /// <summary>Coluna existe com tipo incompatível: só aviso, nada é alterado automaticamente.</summary>
    Conflict,
}

public sealed record StructureItem(string Table, string Description, StructureAction Action, IReadOnlyList<string> Statements, IReadOnlyList<string> Notes);

/// <summary>
/// Prévia das alterações de estrutura. <see cref="Fingerprint"/> identifica exatamente estes comandos: o motor só
/// aplica se a prévia aprovada pelo operador ainda for a atual (nada muda sem ser visto antes).
/// </summary>
public sealed record StructurePlan(string Target, IReadOnlyList<StructureItem> Items, string Fingerprint, string? Error)
{
    public bool HasChanges => Items.Any(i => i.Statements.Count > 0);

    public IEnumerable<string> Statements => Items.SelectMany(i => i.Statements);
}

public sealed record StorageOperationResult(bool Success, string Message);

public sealed record TablePreview(string Table, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, long? TotalRows, string? Error);

/// <summary>
/// Armazenamento atendido pelo motor. No modo integrado é o próprio módulo; no modo serviço chega pelo pipe.
/// <paramref name="databaseId"/> nulo = histórico local (history.db).
/// </summary>
public interface IStorageRuntime
{
    Task<StorageStatus> GetStatusAsync(CancellationToken ct = default);

    Task<StorageOperationResult> TestDatabaseAsync(Guid databaseId, CancellationToken ct = default);

    /// <summary>
    /// Testa a conexão com dados ainda não salvos (botão "Testar conexão" do formulário). A senha vai já protegida
    /// em <c>ProtectedPassword</c>; nada é gravado. Quem testa é o motor (serviço), com a identidade e a rede dele.
    /// </summary>
    Task<StorageOperationResult> TestDatabaseSettingsAsync(Core.Storage.ExternalDatabase draft, CancellationToken ct = default);

    Task<StructurePlan> InspectStructureAsync(Guid? databaseId, CancellationToken ct = default);

    Task<StorageOperationResult> ApplyStructureAsync(Guid? databaseId, string fingerprint, string user, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ListTablesAsync(Guid? databaseId, CancellationToken ct = default);

    Task<TablePreview> PreviewTableAsync(Guid? databaseId, string table, int maxRows, CancellationToken ct = default);

    Task<StorageOperationResult> RunCleanupAsync(string user, CancellationToken ct = default);

    Task<StorageOperationResult> CompactAsync(string user, CancellationToken ct = default);

    /// <summary>Série agregada e estatísticas do histórico local (etapa 6).</summary>
    Task<HistoryResult> QueryHistoryAsync(HistoryQuery query, CancellationToken ct = default);

    /// <summary>Registros brutos do histórico local, em páginas (tabela e exportação).</summary>
    Task<HistoryRawPage> ReadHistoryAsync(HistoryRawRequest request, CancellationToken ct = default);
}
