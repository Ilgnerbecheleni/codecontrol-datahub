using CodeControl.Application.Configuration;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Devices;
using CodeControl.Core.Users;
using Microsoft.Extensions.Logging;

namespace CodeControl.Application.Devices;

/// <summary>O que será afetado ao excluir um dispositivo. Mostrado ao usuário antes da confirmação.</summary>
public sealed record DeviceDeletionImpact(Guid DeviceId, string DeviceName, int VariableCount)
{
    /// <summary>Históricos, alarmes e dashboards ainda não existem nesta versão (etapas 5 a 7).</summary>
    public string Describe() =>
        $"O dispositivo \"{DeviceName}\" e suas {VariableCount} variável(is) serão excluídos permanentemente. " +
        "Os valores em tempo real dessas variáveis deixarão de ser adquiridos.";
}

/// <summary>Casos de uso do cadastro de dispositivos. Sem MediatR: métodos diretos de um serviço injetado.</summary>
public sealed partial class DeviceService(
    IDeviceRepository devices,
    IVariableRepository variables,
    IAuditRepository audit,
    IUserSession session,
    IConfigurationChangeNotifier notifier,
    TimeProvider clock,
    ILogger<DeviceService> logger,
    Core.Licensing.ILicenseProvider? licenses = null)
{
    public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default) => devices.ListAsync(ct);

    public Task<Device?> GetAsync(Guid id, CancellationToken ct = default) => devices.GetAsync(id, ct);

    public async Task<Result<Device>> CreateAsync(Device device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var auth = session.Require(Permission.ManageDevices);
        if (auth.IsFailure)
        {
            return Result<Device>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.CapacityAsync(licenses, device.Enabled ? 1 : 0, 0, ct) is { } licenseError)
        {
            return Result<Device>.Failure(licenseError);
        }

        if (await (device.Protocol == ProtocolType.Calculated ? Licensing.LicenseGuard.FeatureAsync(licenses, Core.Licensing.LicenseFeature.CalculatedVariables, ct) : Task.FromResult<Error?>(null)) is { } featureError)
        {
            return Result<Device>.Failure(featureError);
        }

        Normalize(device);
        var errors = await ValidateAsync(device, isNew: true, ct);
        if (errors.Count > 0)
        {
            return Result<Device>.Failure(errors);
        }

        device.CreatedAt = device.UpdatedAt = clock.GetUtcNow();
        await devices.AddAsync(device, ct);
        await AuditAsync("Criar dispositivo", device, ct);
        LogChanged(logger, "criado", device.Name);
        notifier.Notify(ConfigurationChangeKind.DeviceAdded, device.Id);
        return device;
    }

    public async Task<Result<Device>> UpdateAsync(Device device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var auth = session.Require(Permission.ManageDevices);
        if (auth.IsFailure)
        {
            return Result<Device>.Failure(auth.Errors);
        }

        var existing = await devices.GetAsync(device.Id, ct);
        if (existing is null)
        {
            return Error.NotFound("device.notFound", "Dispositivo não encontrado. Ele pode ter sido excluído.");
        }

        Normalize(device);
        var errors = await ValidateAsync(device, isNew: false, ct);
        if (errors.Count > 0)
        {
            return Result<Device>.Failure(errors);
        }

        device.CreatedAt = existing.CreatedAt;
        device.UpdatedAt = clock.GetUtcNow();
        await devices.UpdateAsync(device, ct);
        await AuditAsync("Alterar dispositivo", device, ct);
        LogChanged(logger, "alterado", device.Name);
        notifier.Notify(ConfigurationChangeKind.DeviceUpdated, device.Id);
        return device;
    }

    public async Task<Result> SetEnabledAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        var device = await devices.GetAsync(id, ct);
        if (device is null)
        {
            return Error.NotFound("device.notFound", "Dispositivo não encontrado.");
        }

        device.Enabled = enabled;
        var result = await UpdateAsync(device, ct);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Errors);
    }

    public async Task<Result<DeviceDeletionImpact>> GetDeletionImpactAsync(Guid id, CancellationToken ct = default)
    {
        var device = await devices.GetAsync(id, ct);
        if (device is null)
        {
            return Error.NotFound("device.notFound", "Dispositivo não encontrado.");
        }

        return new DeviceDeletionImpact(id, device.Name, await variables.CountByDeviceAsync(id, ct));
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageDevices);
        if (auth.IsFailure)
        {
            return auth;
        }

        var device = await devices.GetAsync(id, ct);
        if (device is null)
        {
            return Error.NotFound("device.notFound", "Dispositivo não encontrado.");
        }

        // Variáveis deste dispositivo usadas em expressões de OUTROS dispositivos calculados.
        var own = (await variables.ListByDeviceAsync(id, ct)).ToList();
        var others = (await variables.ListAsync(ct)).Where(v => v.DeviceId != id).ToList();
        var deviceNames = (await devices.ListAsync(ct)).ToDictionary(d => d.Id);
        var catalog = new Core.Calculations.CalculatedReferences(others.Concat(own).Where(v => deviceNames.ContainsKey(v.DeviceId)).Select(v =>
            new Core.Calculations.ReferenceCandidate(v.Id, deviceNames[v.DeviceId].Name, v.Name, deviceNames[v.DeviceId].Protocol == ProtocolType.Calculated ? v.Address ?? string.Empty : null)));
        var ownIds = own.Select(v => v.Id).ToHashSet();
        var dependents = catalog.Candidates
            .Where(c => c.IsCalculated && !ownIds.Contains(c.VariableId) && Core.Calculations.CalculatedExpression.TryParse(c.Expression, out var e, out _)
                && e!.References.Any(r => catalog.Resolve(r).Variable is { } target && ownIds.Contains(target.VariableId)))
            .Select(c => c.FullName)
            .ToList();
        if (dependents.Count > 0)
        {
            return Error.Conflict("Device", $"Variáveis de \"{device.Name}\" são usadas nas calculadas {string.Join(", ", dependents)}. Ajuste essas expressões antes de excluir.");
        }

        await devices.DeleteAsync(id, ct);
        await AuditAsync("Excluir dispositivo", device, ct);
        LogChanged(logger, "excluído", device.Name);
        notifier.Notify(ConfigurationChangeKind.DeviceDeleted, id);
        return Result.Success();
    }

    /// <summary>Duplica o dispositivo e todas as suas variáveis (com novos Ids).</summary>
    public async Task<Result<Device>> DuplicateAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageDevices);
        if (auth.IsFailure)
        {
            return Result<Device>.Failure(auth.Errors);
        }

        var source = await devices.GetAsync(id, ct);
        if (source is null)
        {
            return Error.NotFound("device.notFound", "Dispositivo não encontrado.");
        }

        var name = await NextAvailableNameAsync(source.Name, ct);
        var copy = source.CloneAsNew(name);
        copy.Enabled = false; // cópia nasce desabilitada para não duplicar tráfego no equipamento
        var created = await CreateAsync(copy, ct);
        if (created.IsFailure)
        {
            return created;
        }

        var now = clock.GetUtcNow();
        var copies = (await variables.ListByDeviceAsync(id, ct))
            .Select(v =>
            {
                var c = v.CloneAsNew(v.Name, copy.Id);
                c.CreatedAt = c.UpdatedAt = now;
                return c;
            })
            .ToList();
        await variables.AddRangeAsync(copies, ct);
        notifier.Notify(ConfigurationChangeKind.DeviceUpdated, copy.Id);
        return created;
    }

    private async Task<string> NextAvailableNameAsync(string baseName, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? $"{baseName} (cópia)" : $"{baseName} (cópia {i})";
            if (candidate.Length > Device.MaxNameLength)
            {
                candidate = candidate[^Device.MaxNameLength..];
            }

            if (!await devices.NameExistsAsync(candidate, null, ct))
            {
                return candidate;
            }
        }
    }

    private async Task<List<Error>> ValidateAsync(Device device, bool isNew, CancellationToken ct)
    {
        var errors = DeviceValidator.Validate(device).ToList();
        if (!string.IsNullOrWhiteSpace(device.Name) &&
            await devices.NameExistsAsync(device.Name, isNew ? null : device.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(Device.Name), $"Já existe um dispositivo chamado \"{device.Name}\"."));
        }

        return errors;
    }

    private static void Normalize(Device device)
    {
        device.Name = device.Name?.Trim() ?? string.Empty;
        device.Description = NullIfEmpty(device.Description);
        device.Manufacturer = NullIfEmpty(device.Manufacturer);
        device.Model = NullIfEmpty(device.Model);
        device.Location = NullIfEmpty(device.Location);
        device.Group = NullIfEmpty(device.Group);
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task AuditAsync(string action, Device device, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, "Dispositivo", device.Id.ToString(), device.Name), ct);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dispositivo {Action}: {DeviceName}.")]
    private static partial void LogChanged(ILogger logger, string action, string deviceName);
}
