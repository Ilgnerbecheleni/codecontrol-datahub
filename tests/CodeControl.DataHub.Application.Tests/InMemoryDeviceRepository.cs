using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Application.Tests;

/// <summary>
/// Fake com estado: mais legível que configurar um mock para cada chamada.
/// O IUnitOfWork fica com NSubstitute, porque ali só queremos verificar se foi chamado.
/// </summary>
internal sealed class InMemoryDeviceRepository : IDeviceRepository
{
    private readonly Dictionary<DeviceId, Device> _devices = [];

    public IReadOnlyCollection<Device> All => _devices.Values;

    public Task<Device?> GetAsync(DeviceId id, CancellationToken ct) =>
        Task.FromResult(_devices.GetValueOrDefault(id));

    public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Device>>([.. _devices.Values]);

    public Task<bool> NameExistsAsync(string name, DeviceId? except, CancellationToken ct) =>
        Task.FromResult(_devices.Values.Any(d =>
            d.Id != except && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)));

    public Task AddAsync(Device device, CancellationToken ct)
    {
        _devices.Add(device.Id, device);
        return Task.CompletedTask;
    }

    public void Remove(Device device) => _devices.Remove(device.Id);
}
