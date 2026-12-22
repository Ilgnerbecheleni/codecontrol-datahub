using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;

namespace CodeControl.Infrastructure.Ipc;

/// <summary><see cref="IStorageRuntime"/> atendido pelo serviço do Windows, pelo mesmo pipe do motor.</summary>
public sealed class PipeStorageRuntime(PipeRuntimeClient client) : IStorageRuntime
{
    public async Task<StorageStatus> GetStatusAsync(CancellationToken ct = default) =>
        (await client.SendStorageAsync(new StorageRequest(StorageOperation.Status), ct).ConfigureAwait(false)).Status
        ?? throw new InvalidDataException("Resposta sem estado do armazenamento.");

    public async Task<StorageOperationResult> TestDatabaseAsync(Guid databaseId, CancellationToken ct = default) =>
        Result(await client.SendStorageAsync(new StorageRequest(StorageOperation.TestDatabase, databaseId), ct).ConfigureAwait(false));

    public async Task<StorageOperationResult> TestDatabaseSettingsAsync(Core.Storage.ExternalDatabase draft, CancellationToken ct = default) =>
        Result(await client.SendStorageAsync(new StorageRequest(StorageOperation.TestDatabaseSettings, Draft: draft), ct).ConfigureAwait(false));

    public async Task<StructurePlan> InspectStructureAsync(Guid? databaseId, CancellationToken ct = default) =>
        (await client.SendStorageAsync(new StorageRequest(StorageOperation.InspectStructure, databaseId), ct).ConfigureAwait(false)).Plan
        ?? throw new InvalidDataException("Resposta sem prévia de estrutura.");

    public async Task<StorageOperationResult> ApplyStructureAsync(Guid? databaseId, string fingerprint, string user, CancellationToken ct = default) =>
        Result(await client.SendStorageAsync(new StorageRequest(StorageOperation.ApplyStructure, databaseId, fingerprint), ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<string>> ListTablesAsync(Guid? databaseId, CancellationToken ct = default) =>
        (await client.SendStorageAsync(new StorageRequest(StorageOperation.ListTables, databaseId), ct).ConfigureAwait(false)).Tables ?? [];

    public async Task<TablePreview> PreviewTableAsync(Guid? databaseId, string table, int maxRows, CancellationToken ct = default) =>
        (await client.SendStorageAsync(new StorageRequest(StorageOperation.PreviewTable, databaseId, Table: table, MaxRows: maxRows), ct).ConfigureAwait(false)).Preview
        ?? throw new InvalidDataException("Resposta sem dados da tabela.");

    public async Task<StorageOperationResult> RunCleanupAsync(string user, CancellationToken ct = default) =>
        Result(await client.SendStorageAsync(new StorageRequest(StorageOperation.Cleanup), ct).ConfigureAwait(false));

    public async Task<StorageOperationResult> CompactAsync(string user, CancellationToken ct = default) =>
        Result(await client.SendStorageAsync(new StorageRequest(StorageOperation.Compact), ct).ConfigureAwait(false));

    public async Task<HistoryResult> QueryHistoryAsync(HistoryQuery query, CancellationToken ct = default) =>
        (await client.SendStorageAsync(new StorageRequest(StorageOperation.QueryHistory, Query: query), ct).ConfigureAwait(false)).History
        ?? throw new InvalidDataException("Resposta sem dados do histórico.");

    public async Task<HistoryRawPage> ReadHistoryAsync(HistoryRawRequest request, CancellationToken ct = default) =>
        (await client.SendStorageAsync(new StorageRequest(StorageOperation.ReadHistory, Raw: request), ct).ConfigureAwait(false)).RawPage
        ?? throw new InvalidDataException("Resposta sem registros do histórico.");

    private static StorageOperationResult Result(StorageResponse response) =>
        response.Result ?? throw new InvalidDataException("Resposta sem resultado.");
}
