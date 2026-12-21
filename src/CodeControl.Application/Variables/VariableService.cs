using CodeControl.Application.Configuration;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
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
    ILogger<VariableService> logger)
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

        return errors;
    }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Variável {Action}: {VariableName}.")]
    private static partial void LogChanged(ILogger logger, string action, string variableName);
}
