using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Application.Abstractions;

/// <summary>Porta de persistência do cadastro. Implementada na Infrastructure (EF Core).</summary>
public interface IDeviceRepository
{
    Task<Device?> GetAsync(DeviceId id, CancellationToken ct);

    Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct);

    /// <summary>Compara sem diferenciar maiúsculas. <paramref name="except"/> ignora o próprio device numa edição.</summary>
    Task<bool> NameExistsAsync(string name, DeviceId? except, CancellationToken ct);

    Task AddAsync(Device device, CancellationToken ct);

    void Remove(Device device);
}
