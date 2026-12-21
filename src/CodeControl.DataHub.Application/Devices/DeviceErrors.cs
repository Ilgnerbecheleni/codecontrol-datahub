using CodeControl.DataHub.Domain.Common;

namespace CodeControl.DataHub.Application.Devices;

public static class DeviceErrors
{
    public static Error NotFound(Guid id) => Error.NotFound("device.notFound", $"Device {id} não encontrado.");

    public static Error DuplicateName(string name) =>
        Error.Conflict("device.name", $"Já existe um device chamado '{name.Trim()}'.");

    public static Error MustBeInactive(string action) =>
        Error.Conflict("device.status", $"Desative o device antes de {action}.");
}
