using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Devices;
using Microsoft.EntityFrameworkCore;

namespace CodeControl.DataHub.Infrastructure.Persistence;

/// <summary>Repositório do cadastro (escopo de request). As variáveis vêm junto (AutoInclude).</summary>
public sealed class EfDeviceRepository(DataHubDbContext db) : IDeviceRepository, IUnitOfWork
{
    public Task<Device?> GetAsync(DeviceId id, CancellationToken ct) =>
        db.Devices.FirstOrDefaultAsync(d => d.Id == id, ct);

    public async Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct) =>
        await db.Devices.OrderBy(d => d.Name).ToListAsync(ct);

    public Task<bool> NameExistsAsync(string name, DeviceId? except, CancellationToken ct)
    {
        var normalized = DataHubDbContext.Normalize(name);
        return db.Devices.AnyAsync(
            d => EF.Property<string>(d, Configurations.DeviceConfiguration.NormalizedName) == normalized &&
                 (except == null || d.Id != except),
            ct);
    }

    public async Task AddAsync(Device device, CancellationToken ct) => await db.Devices.AddAsync(device, ct);

    public void Remove(Device device) => db.Devices.Remove(device);

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
