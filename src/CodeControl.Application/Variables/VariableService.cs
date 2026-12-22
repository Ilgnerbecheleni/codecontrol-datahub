using CodeControl.Application.Configuration;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Calculations;
using CodeControl.Core.Devices;
using CodeControl.Core.Common;
using CodeControl.Core.Users;
using CodeControl.Core.Variables;
using Microsoft.Extensions.Logging;

namespace CodeControl.Application.Variables;

public sealed partial class VariableService(
    IVariableRepository variables,
    IDeviceRepository devices,
    IAuditRepository audit,
    IUserSession session,
    IConfigurationChangeNotifier notifier,
    TimeProvider clock,
    ILogger<VariableService> logger,
    Core.Licensing.ILicenseProvider? licenses = null)
{
    public Task<IReadOnlyList<Variable>> ListAsync(CancellationToken ct = default) => variables.ListAsync(ct);

    public Task<IReadOnlyList<Variable>> ListByDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        variables.ListByDeviceAsync(deviceId, ct);

    public Task<Variable?> GetAsync(Guid id, CancellationToken ct = default) => variables.GetAsync(id, ct);

    public async Task<Result<Variable>> CreateAsync(Variable variable, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(variable);
        var auth = session.Require(Permission.ManageVariables);
        if (auth.IsFailure)
        {
            return Result<Variable>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.CapacityAsync(licenses, 0, variable.Enabled ? 1 : 0, ct) is { } licenseError)
        {
            return Result<Variable>.Failure(licenseError);
        }

        Normalize(variable);
        var errors = await ValidateAsync(variable, isNew: true, ct);
        if (errors.Count > 0)
        {
            return Result<Variable>.Failure(errors);
        }

        variable.CreatedAt = variable.UpdatedAt = clock.GetUtcNow();
        await variables.AddAsync(variable, ct);
        await AuditAsync("Criar variável", variable, ct);
        LogChanged(logger, "criada", variable.Name);
        notifier.Notify(ConfigurationChangeKind.VariableAdded, variable.Id);
        return variable;
    }

    public async Task<Result<Variable>> UpdateAsync(Variable variable, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(variable);
        var auth = session.Require(Permission.ManageVariables);
        if (auth.IsFailure)
        {
            return Result<Variable>.Failure(auth.Errors);
        }

        var existing = await variables.GetAsync(variable.Id, ct);
        if (existing is null)
        {
            return Error.NotFound("variable.notFound", "Variável não encontrada. Ela pode ter sido excluída.");
        }

        Normalize(variable);
        var errors = await ValidateAsync(variable, isNew: false, ct);
        if (errors.Count > 0)
        {
            return Result<Variable>.Failure(errors);
        }

        variable.CreatedAt = existing.CreatedAt;
        variable.UpdatedAt = clock.GetUtcNow();
        await variables.UpdateAsync(variable, ct);
        await AuditAsync("Alterar variável", variable, ct);
        LogChanged(logger, "alterada", variable.Name);
        notifier.Notify(ConfigurationChangeKind.VariableUpdated, variable.Id);
        return variable;
    }

    /// <summary>
    /// Cria várias variáveis de uma vez (ex.: campos escolhidos de uma mensagem JSON MQTT). Tudo ou nada:
    /// se alguma for inválida, nenhuma é gravada e os erros voltam com o nome de cada variável.
    /// </summary>
    public async Task<Result<IReadOnlyList<Variable>>> CreateManyAsync(IReadOnlyList<Variable> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var auth = session.Require(Permission.ManageVariables);
        if (auth.IsFailure)
        {
            return Result<IReadOnlyList<Variable>>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.CapacityAsync(licenses, 0, items.Count(v => v.Enabled), ct) is { } licenseError)
        {
            return Result<IReadOnlyList<Variable>>.Failure(licenseError);
        }

        if (items.Count == 0)
        {
            return Result<IReadOnlyList<Variable>>.Failure(Error.Validation("Variables", "Selecione pelo menos um campo."));
        }

        var errors = new List<Error>();
        foreach (var variable in items)
        {
            Normalize(variable);
            errors.AddRange((await ValidateAsync(variable, isNew: true, ct)).Select(e => e with { Message = $"{variable.Name}: {e.Message}" }));
        }

        foreach (var duplicate in items.GroupBy(v => (v.DeviceId, v.Name.ToUpperInvariant())).Where(g => g.Count() > 1))
        {
            errors.Add(Error.Conflict(nameof(Variable.Name), $"O nome \"{duplicate.First().Name}\" foi usado mais de uma vez."));
        }

        if (errors.Count > 0)
        {
            return Result<IReadOnlyList<Variable>>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        foreach (var variable in items)
        {
            variable.CreatedAt = variable.UpdatedAt = now;
        }

        await variables.AddRangeAsync(items, ct);
        foreach (var variable in items)
        {
            await AuditAsync("Criar variável", variable, ct);
        }

        LogCreatedMany(logger, items.Count, items[0].DeviceId);
        notifier.Notify(ConfigurationChangeKind.VariableAdded, items[0].Id);
        return Result<IReadOnlyList<Variable>>.Success(items);
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageVariables);
        if (auth.IsFailure)
        {
            return auth;
        }

        var variable = await variables.GetAsync(id, ct);
        if (variable is null)
        {
            return Error.NotFound("variable.notFound", "Variável não encontrada.");
        }

        if (await DependentsAsync(id, ct) is { Count: > 0 } dependents)
        {
            return Error.Conflict("Variable", $"\"{variable.Name}\" é usada nas variáveis calculadas {string.Join(", ", dependents)}. Ajuste ou exclua essas expressões antes.");
        }

        await variables.DeleteAsync(id, ct);
        await AuditAsync("Excluir variável", variable, ct);
        LogChanged(logger, "excluída", variable.Name);
        notifier.Notify(ConfigurationChangeKind.VariableDeleted, id);
        return Result.Success();
    }

    public async Task<Result<Variable>> DuplicateAsync(Guid id, CancellationToken ct = default)
    {
        var source = await variables.GetAsync(id, ct);
        if (source is null)
        {
            return Error.NotFound("variable.notFound", "Variável não encontrada.");
        }

        for (var i = 1; ; i++)
        {
            var name = i == 1 ? $"{source.Name}_copia" : $"{source.Name}_copia{i}";
            if (!await variables.NameExistsAsync(source.DeviceId, name, null, ct))
            {
                return await CreateAsync(source.CloneAsNew(name), ct);
            }
        }
    }

    private async Task<List<Error>> ValidateAsync(Variable variable, bool isNew, CancellationToken ct)
    {
        var device = variable.DeviceId == Guid.Empty ? null : await devices.GetAsync(variable.DeviceId, ct);
        if (device is null)
        {
            return [Error.Validation(nameof(Variable.DeviceId), "Selecione um dispositivo existente.")];
        }

        var errors = VariableValidator.Validate(variable, device.Protocol).ToList();
        if (!string.IsNullOrWhiteSpace(variable.Name) &&
            await variables.NameExistsAsync(variable.DeviceId, variable.Name, isNew ? null : variable.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(Variable.Name), $"Já existe uma variável chamada \"{variable.Name}\" em \"{device.Name}\"."));
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        var catalog = await ReferenceCatalogAsync(variable, device, ct);
        if (device.Protocol == ProtocolType.Calculated && CalculatedExpression.TryParse(variable.Address, out var expression, out _))
        {
            errors.AddRange(catalog.Validate(variable.Id, expression!).Select(m => Error.Validation(nameof(Variable.Address), m)));
        }

        // Renomear ou mudar de dispositivo quebraria as expressões que usam esta variável.
        if (!isNew && await variables.GetAsync(variable.Id, ct) is { } existing
            && (!existing.Name.Equals(variable.Name, StringComparison.OrdinalIgnoreCase) || existing.DeviceId != variable.DeviceId)
            && await DependentsAsync(existing.Id, ct) is { Count: > 0 } dependents)
        {
            errors.Add(Error.Validation(nameof(Variable.Name), $"Não dá para renomear ou mover: usada nas variáveis calculadas {string.Join(", ", dependents)}. Ajuste as expressões antes."));
        }

        return errors;
    }

    /// <summary>Todas as variáveis, com a que está sendo salva no lugar da versão gravada.</summary>
    private async Task<CalculatedReferences> ReferenceCatalogAsync(Variable? changed, Core.Devices.Device? changedDevice, CancellationToken ct)
    {
        var deviceById = (await devices.ListAsync(ct)).ToDictionary(d => d.Id);
        if (changedDevice is not null)
        {
            deviceById[changedDevice.Id] = changedDevice;
        }

        var all = (await variables.ListAsync(ct)).Where(v => v.Id != changed?.Id).ToList();
        if (changed is not null)
        {
            all.Add(changed);
        }

        return new CalculatedReferences(all.Where(v => deviceById.ContainsKey(v.DeviceId)).Select(v =>
        {
            var d = deviceById[v.DeviceId];
            return new ReferenceCandidate(v.Id, d.Name, v.Name, d.Protocol == ProtocolType.Calculated ? v.Address ?? string.Empty : null);
        }));
    }

    /// <summary>Nomes das variáveis calculadas cujas expressões usam <paramref name="variableId"/>.</summary>
    public async Task<IReadOnlyList<string>> DependentsAsync(Guid variableId, CancellationToken ct = default)
    {
        var catalog = await ReferenceCatalogAsync(null, null, ct);
        return catalog.Candidates
            .Where(c => c.IsCalculated && c.VariableId != variableId && CalculatedExpression.TryParse(c.Expression, out var e, out _)
                && e!.References.Any(r => catalog.Resolve(r).Variable?.VariableId == variableId))
            .Select(c => c.VariableName)
            .ToList();
    }

    /// <summary>Valida uma expressão sem salvar (botão "Verificar" do editor).</summary>
    public async Task<IReadOnlyList<string>> CheckExpressionAsync(Guid variableId, string? expression, CancellationToken ct = default)
    {
        if (!CalculatedExpression.TryParse(expression, out var parsed, out var error))
        {
            return [error!];
        }

        return (await ReferenceCatalogAsync(null, null, ct)).Validate(variableId, parsed!);
    }

    /// <summary>Nomes que podem ir entre colchetes, para a ajuda do editor.</summary>
    public async Task<IReadOnlyList<ReferenceCandidate>> ReferenceCandidatesAsync(CancellationToken ct = default) =>
        (await ReferenceCatalogAsync(null, null, ct)).Candidates;

    private static void Normalize(Variable variable)
    {
        variable.Name = variable.Name?.Trim() ?? string.Empty;
        variable.Description = string.IsNullOrWhiteSpace(variable.Description) ? null : variable.Description.Trim();
        variable.Group = string.IsNullOrWhiteSpace(variable.Group) ? null : variable.Group.Trim();
        variable.Address = string.IsNullOrWhiteSpace(variable.Address) ? null : variable.Address.Trim();
        variable.Unit = string.IsNullOrWhiteSpace(variable.Unit) ? null : variable.Unit.Trim();
    }

    private Task AuditAsync(string action, Variable variable, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, "Variável", variable.Id.ToString(), variable.Name), ct);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} variáveis criadas de uma vez no dispositivo {DeviceId}.")]
    private static partial void LogCreatedMany(ILogger logger, int count, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Variável {Action}: {VariableName}.")]
    private static partial void LogChanged(ILogger logger, string action, string variableName);
}
