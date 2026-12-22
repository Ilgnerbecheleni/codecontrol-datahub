using CodeControl.Application.Configuration;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Storage;
using CodeControl.Core.Users;

namespace CodeControl.Application.Storage;

/// <summary>
/// Cadastros de armazenamento: limites do histórico local, bancos externos e tabelas personalizadas.
/// Toda alteração exige permissão, é auditada (sem senhas) e avisa o motor para recarregar.
/// </summary>
public sealed class StorageConfigurationService(
    IExternalDatabaseRepository databases,
    IStorageTableRepository tables,
    IVariableRepository variables,
    ISettingsRepository settings,
    ISchemaChangeRepository schemaChanges,
    ISecretProtector secrets,
    IAuditRepository audit,
    IUserSession session,
    IConfigurationChangeNotifier notifier,
    TimeProvider clock,
    Core.Licensing.ILicenseProvider? licenses = null,
    CodeControl.Contracts.IStorageRuntime? runtime = null)
{
    /// <summary>
    /// "Testar conexão" do formulário, antes de salvar: monta o banco com a senha digitada (protegida aqui, nunca
    /// em texto pelo pipe) ou a já guardada, e pede ao motor para conectar. Nada é gravado nem auditado.
    /// </summary>
    public async Task<Result<string>> TestDatabaseSettingsAsync(ExternalDatabase draft, SecretUpdate password, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return Result<string>.Failure(auth.Errors);
        }

        if (runtime is null)
        {
            return Result<string>.Failure(Error.Validation("Runtime", "O motor de armazenamento não está disponível para testar."));
        }

        var existing = await databases.GetAsync(draft.Id, ct);
        draft.ProtectedPassword = draft.IntegratedSecurity ? null : password.Action switch
        {
            SecretAction.Clear => null,
            SecretAction.Set when !string.IsNullOrEmpty(password.Value) => secrets.Protect(password.Value),
            SecretAction.Set => null,
            _ => existing?.ProtectedPassword,
        };
        var result = await runtime.TestDatabaseSettingsAsync(draft, ct);
        return result.Success ? Result<string>.Success(result.Message) : Result<string>.Failure(Error.Validation("Connection", result.Message));
    }

    // ---------------- Limites globais ----------------

    public async Task<StorageLimits> GetLimitsAsync(CancellationToken ct = default)
    {
        try
        {
            return StorageLimits.Read(await settings.GetAsync(StorageLimits.SettingsKey, ct));
        }
        catch (System.Text.Json.JsonException)
        {
            return new StorageLimits();
        }
    }

    public async Task<Result<StorageLimits>> SaveLimitsAsync(StorageLimits limits, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return Result<StorageLimits>.Failure(auth.Errors);
        }

        limits = limits with { Directory = string.IsNullOrWhiteSpace(limits.Directory) ? null : limits.Directory.Trim() };
        var errors = limits.Validate().ToList();
        if (errors.Count > 0)
        {
            return Result<StorageLimits>.Failure(errors);
        }

        var previous = await GetLimitsAsync(ct);
        await settings.SetAsync(StorageLimits.SettingsKey, limits.Write(), ct);
        await AuditAsync("Configurar limites do histórico", "Armazenamento", Guid.Empty,
            $"tamanho {limits.MaxSizeMb} MB · registros {limits.MaxRecords} · retenção {limits.RetentionDays} dias · disco livre {limits.MinFreeDiskMb} MB · ação {limits.LimitAction}" +
            (previous.Directory != limits.Directory ? $" · pasta: {limits.Directory ?? "padrão"} (vale ao reiniciar o motor)" : string.Empty), ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, Guid.Empty);
        return limits;
    }

    // ---------------- Bancos externos ----------------

    public Task<IReadOnlyList<ExternalDatabase>> ListDatabasesAsync(CancellationToken ct = default) => databases.ListAsync(ct);

    public Task<ExternalDatabase?> GetDatabaseAsync(Guid id, CancellationToken ct = default) => databases.GetAsync(id, ct);

    public async Task<Result<ExternalDatabase>> SaveDatabaseAsync(ExternalDatabase database, SecretUpdate password, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return Result<ExternalDatabase>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.FeatureAsync(licenses, Core.Licensing.LicenseFeature.ExternalDatabases, ct) is { } licenseError)
        {
            return Result<ExternalDatabase>.Failure(licenseError);
        }

        database.Name = database.Name?.Trim() ?? string.Empty;
        database.Host = database.Host?.Trim() ?? string.Empty;
        database.Database = database.Database?.Trim() ?? string.Empty;
        database.UserName = string.IsNullOrWhiteSpace(database.UserName) ? null : database.UserName.Trim();
        database.Schema = string.IsNullOrWhiteSpace(database.Schema) ? null : database.Schema.Trim();
        database.VariablesTable = database.VariablesTable?.Trim() ?? string.Empty;
        database.HistoryTable = database.HistoryTable?.Trim() ?? string.Empty;
        if (database.IntegratedSecurity)
        {
            database.UserName = null;
        }

        var existing = await databases.GetAsync(database.Id, ct);
        var errors = database.Validate().ToList();
        if (database.Name.Length > 0 && await databases.NameExistsAsync(database.Name, existing is null ? null : database.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(ExternalDatabase.Name), $"Já existe um banco externo chamado \"{database.Name}\"."));
        }

        if (errors.Count > 0)
        {
            return Result<ExternalDatabase>.Failure(errors);
        }

        database.ProtectedPassword = database.IntegratedSecurity ? null : password.Action switch
        {
            SecretAction.Clear => null,
            SecretAction.Set when !string.IsNullOrEmpty(password.Value) => secrets.Protect(password.Value),
            SecretAction.Set => null,
            _ => existing?.ProtectedPassword,
        };
        var now = clock.GetUtcNow();
        database.UpdatedAt = now;
        if (existing is null)
        {
            database.CreatedAt = now;
            await databases.AddAsync(database, ct);
        }
        else
        {
            database.CreatedAt = existing.CreatedAt;
            await databases.UpdateAsync(database, ct);
        }

        await AuditAsync(existing is null ? "Criar banco externo" : "Alterar banco externo", "Banco externo", database.Id,
            $"{database.Name} · {database.Endpoint} · usuário: {(database.IntegratedSecurity ? "autenticação integrada" : database.UserName)} · senha: {(password.Action == SecretAction.Keep ? "mantida" : password.Action == SecretAction.Clear ? "removida" : "alterada")} · {(database.Enabled ? "habilitado" : "desabilitado")}", ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, database.Id);
        return database;
    }

    public async Task<Result> SetDatabaseEnabledAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return auth;
        }

        var database = await databases.GetAsync(id, ct);
        if (database is null)
        {
            return Error.NotFound("storage.database.notFound", "Banco externo não encontrado.");
        }

        database.Enabled = enabled;
        database.UpdatedAt = clock.GetUtcNow();
        await databases.UpdateAsync(database, ct);
        await AuditAsync(enabled ? "Habilitar banco externo" : "Desabilitar banco externo", "Banco externo", id, database.Name, ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, id);
        return Result.Success();
    }

    public async Task<Result> DeleteDatabaseAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return auth;
        }

        var database = await databases.GetAsync(id, ct);
        if (database is null)
        {
            return Error.NotFound("storage.database.notFound", "Banco externo não encontrado.");
        }

        var users = (await variables.ListAsync(ct))
            .Where(v => StorageTargetSet.Parse(v.StorageTargets).External.Contains(id))
            .Select(v => $"variável {v.Name}")
            .Concat((await tables.ListAsync(ct)).Where(t => t.DestinationId == id).Select(t => $"tabela {t.Name}"))
            .ToList();
        if (users.Count > 0)
        {
            return Error.Conflict("Database", $"O banco \"{database.Name}\" é destino de: {string.Join(", ", users.Take(10))}{(users.Count > 10 ? $" e mais {users.Count - 10}" : string.Empty)}. Troque o destino desses itens antes de excluir.");
        }

        await databases.DeleteAsync(id, ct);
        await AuditAsync("Excluir banco externo", "Banco externo", id, database.Name, ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, id);
        return Result.Success();
    }

    // ---------------- Tabelas personalizadas ----------------

    public Task<IReadOnlyList<StorageTable>> ListTablesAsync(CancellationToken ct = default) => tables.ListAsync(ct);

    public async Task<Result<StorageTable>> SaveTableAsync(StorageTable table, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return Result<StorageTable>.Failure(auth.Errors);
        }

        table.Name = table.Name?.Trim() ?? string.Empty;
        table.TableName = table.TableName?.Trim() ?? string.Empty;
        table.Columns = [.. table.Columns.Select(c => c with { ColumnName = c.ColumnName.Trim() })];
        var existing = await tables.GetAsync(table.Id, ct);
        var errors = table.Validate().ToList();
        if (table.Name.Length > 0 && await tables.NameExistsAsync(table.Name, existing is null ? null : table.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(StorageTable.Name), $"Já existe uma tabela personalizada chamada \"{table.Name}\"."));
        }

        var all = await tables.ListAsync(ct);
        if (all.Any(t => t.Id != table.Id && t.DestinationId == table.DestinationId && string.Equals(t.TableName, table.TableName, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add(Error.Conflict(nameof(StorageTable.TableName), $"Outra tabela personalizada já grava em \"{table.TableName}\" neste destino."));
        }

        if (table.DestinationId is null && table.TableName is "History" or "Variables" or "Meta" or "HistoryView")
        {
            errors.Add(Error.Validation(nameof(StorageTable.TableName), "Esse nome é reservado no histórico local."));
        }

        if (table.DestinationId is { } destination)
        {
            if (await databases.GetAsync(destination, ct) is not { } database)
            {
                errors.Add(Error.Validation(nameof(StorageTable.DestinationId), "Selecione um banco de destino existente."));
            }
            else if (string.Equals(database.HistoryTable, table.TableName, StringComparison.OrdinalIgnoreCase) || string.Equals(database.VariablesTable, table.TableName, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(Error.Validation(nameof(StorageTable.TableName), "Esse nome já é usado pelo histórico normalizado deste banco."));
            }
        }

        foreach (var column in table.Columns)
        {
            if (await variables.GetAsync(column.VariableId, ct) is null)
            {
                errors.Add(Error.Validation(nameof(StorageTable.Columns), $"A variável da coluna '{column.ColumnName}' não existe mais."));
            }
        }

        if (table.TriggerVariableId is { } trigger && await variables.GetAsync(trigger, ct) is null)
        {
            errors.Add(Error.Validation(nameof(StorageTable.TriggerVariableId), "A variável de disparo não existe mais."));
        }

        if (errors.Count > 0)
        {
            return Result<StorageTable>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        table.UpdatedAt = now;
        if (existing is null)
        {
            table.CreatedAt = now;
            await tables.AddAsync(table, ct);
        }
        else
        {
            table.CreatedAt = existing.CreatedAt;
            await tables.UpdateAsync(table, ct);
        }

        await AuditAsync(existing is null ? "Criar tabela personalizada" : "Alterar tabela personalizada", "Tabela personalizada", table.Id,
            $"{table.Name} → {table.TableName} · {table.Columns.Count} coluna(s) · {(table.Enabled ? "habilitada" : "desabilitada")}", ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, table.Id);
        return table;
    }

    public async Task<Result> SetTableEnabledAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return auth;
        }

        var table = await tables.GetAsync(id, ct);
        if (table is null)
        {
            return Error.NotFound("storage.table.notFound", "Tabela personalizada não encontrada.");
        }

        table.Enabled = enabled;
        table.UpdatedAt = clock.GetUtcNow();
        await tables.UpdateAsync(table, ct);
        await AuditAsync(enabled ? "Habilitar tabela personalizada" : "Desabilitar tabela personalizada", "Tabela personalizada", id, table.Name, ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, id);
        return Result.Success();
    }

    /// <summary>Exclui só o cadastro. A tabela no banco e as linhas já gravadas ficam intactas.</summary>
    public async Task<Result> DeleteTableAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageStorage);
        if (auth.IsFailure)
        {
            return auth;
        }

        var table = await tables.GetAsync(id, ct);
        if (table is null)
        {
            return Error.NotFound("storage.table.notFound", "Tabela personalizada não encontrada.");
        }

        await tables.DeleteAsync(id, ct);
        await AuditAsync("Excluir tabela personalizada", "Tabela personalizada", id, $"{table.Name} (a tabela {table.TableName} e seus dados foram mantidos no banco)", ct);
        notifier.Notify(ConfigurationChangeKind.StorageChanged, id);
        return Result.Success();
    }

    public Task<IReadOnlyList<SchemaChange>> ListSchemaChangesAsync(int limit = 50, CancellationToken ct = default) => schemaChanges.ListRecentAsync(limit, ct);

    private Task AuditAsync(string action, string entityType, Guid id, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, entityType, id == Guid.Empty ? null : id.ToString(), details), ct);
}
