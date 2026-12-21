using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Devices;

/// <summary>
/// Casos de uso do cadastro de devices, variáveis e conexões.
/// Orquestra: carrega o agregado, delega as regras ao domínio, checa o que envolve
/// outros agregados (nome único) e confirma via <see cref="IUnitOfWork"/>.
/// </summary>
public sealed class DeviceCatalogService(
    IDeviceRepository devices, IUnitOfWork unitOfWork, IDeviceChangeNotifier changeNotifier)
{
    public async Task<IReadOnlyList<DeviceDto>> ListAsync(CancellationToken ct = default) =>
        [.. (await devices.ListAsync(ct)).Select(DeviceMapper.ToDto)];

    public async Task<Result<DeviceDto>> GetAsync(Guid id, CancellationToken ct = default)
    {
        var device = await devices.GetAsync(new DeviceId(id), ct);
        return device is null ? DeviceErrors.NotFound(id) : DeviceMapper.ToDto(device);
    }

    public async Task<Result<DeviceDto>> CreateAsync(CreateDeviceCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var created = Device.Create(command.Name, command.Type, command.Protocol, command.ReadInterval, command.Metadata);
        if (created.IsFailure)
        {
            return Result<DeviceDto>.Failure(created.Errors);
        }

        if (await devices.NameExistsAsync(command.Name.Trim(), except: null, ct))
        {
            return DeviceErrors.DuplicateName(command.Name);
        }

        await devices.AddAsync(created.Value, ct);
        await unitOfWork.SaveChangesAsync(ct);
        changeNotifier.NotifyChanged();
        return DeviceMapper.ToDto(created.Value);
    }

    public Task<Result<DeviceDto>> UpdateAsync(Guid id, UpdateDeviceCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ChangeAsync(id, ct: ct, change: async device =>
        {
            if (!string.IsNullOrWhiteSpace(command.Name) &&
                await devices.NameExistsAsync(command.Name.Trim(), except: device.Id, ct))
            {
                return DeviceErrors.DuplicateName(command.Name);
            }

            return device.UpdateDetails(command.Name, command.Type, command.ReadInterval, command.Metadata);
        });
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var device = await devices.GetAsync(new DeviceId(id), ct);
        if (device is null)
        {
            return DeviceErrors.NotFound(id);
        }

        if (device.Status == DeviceStatus.Active)
        {
            return DeviceErrors.MustBeInactive("excluí-lo");
        }

        devices.Remove(device);
        await unitOfWork.SaveChangesAsync(ct);
        changeNotifier.NotifyChanged();
        return Result.Success();
    }

    public Task<Result<DeviceDto>> ConfigureConnectionAsync(Guid id, ConnectionDto connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return ChangeAsync(id, ct: ct, change: device =>
        {
            var settings = DeviceMapper.ToSettings(connection, device.Protocol);
            return Task.FromResult(settings.IsSuccess ? device.ConfigureConnection(settings.Value) : settings);
        });
    }

    public Task<Result<DeviceDto>> ActivateAsync(Guid id, CancellationToken ct = default) =>
        ChangeAsync(id, ct: ct, change: device => Task.FromResult(device.Activate()));

    public Task<Result<DeviceDto>> DeactivateAsync(Guid id, CancellationToken ct = default) =>
        ChangeAsync(id, ct: ct, change: device =>
        {
            device.Deactivate();
            return Task.FromResult(Result.Success());
        });

    public async Task<Result<VariableDto>> AddVariableAsync(Guid id, VariableCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Variable? added = null;
        var result = await ChangeAsync(id, ct: ct, change: device =>
        {
            var definition = DeviceMapper.ToDefinition(command, device.Protocol);
            if (definition.IsFailure)
            {
                return Task.FromResult<Result>(definition);
            }

            var variable = device.AddVariable(definition.Value);
            added = variable.IsSuccess ? variable.Value : null;
            return Task.FromResult<Result>(variable);
        });

        return result.IsSuccess ? DeviceMapper.ToDto(added!) : Result<VariableDto>.Failure(result.Errors);
    }

    public async Task<Result<VariableDto>> UpdateVariableAsync(
        Guid id, Guid variableId, VariableCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Variable? updated = null;
        var result = await ChangeAsync(id, ct: ct, change: device =>
        {
            var definition = DeviceMapper.ToDefinition(command, device.Protocol);
            if (definition.IsFailure)
            {
                return Task.FromResult<Result>(definition);
            }

            var variable = device.UpdateVariable(new VariableId(variableId), definition.Value);
            updated = variable.IsSuccess ? variable.Value : null;
            return Task.FromResult<Result>(variable);
        });

        return result.IsSuccess ? DeviceMapper.ToDto(updated!) : Result<VariableDto>.Failure(result.Errors);
    }

    public async Task<Result> RemoveVariableAsync(Guid id, Guid variableId, CancellationToken ct = default) =>
        await ChangeAsync(id, ct: ct, change: device => Task.FromResult(device.RemoveVariable(new VariableId(variableId))));

    /// <summary>Carrega → altera → salva só se a alteração deu certo. Evita repetir o mesmo esqueleto.</summary>
    private async Task<Result<DeviceDto>> ChangeAsync(Guid id, Func<Device, Task<Result>> change, CancellationToken ct)
    {
        var device = await devices.GetAsync(new DeviceId(id), ct);
        if (device is null)
        {
            return DeviceErrors.NotFound(id);
        }

        var result = await change(device);
        if (result.IsFailure)
        {
            return Result<DeviceDto>.Failure(result.Errors);
        }

        await unitOfWork.SaveChangesAsync(ct);
        changeNotifier.NotifyChanged();
        return DeviceMapper.ToDto(device);
    }
}
