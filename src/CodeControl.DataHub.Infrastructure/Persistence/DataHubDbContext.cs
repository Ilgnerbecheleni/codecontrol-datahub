using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;

namespace CodeControl.DataHub.Infrastructure.Persistence;

/// <summary>Um único DbContext para os dois providers. As migrations ficam em um assembly por provider.</summary>
public sealed class DataHubDbContext(DbContextOptions<DataHubDbContext> options) : DbContext(options)
{
    public DbSet<Device> Devices => Set<Device>();

    public DbSet<ReadingRow> Readings => Set<ReadingRow>();

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<Device>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Property<string>(DeviceConfiguration.NormalizedName).CurrentValue = Normalize(entry.Entity.Name);
            }
        }

        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    internal static string Normalize(string name) => name.Trim().ToUpperInvariant();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(DataHubDbContext).Assembly);
    }
}
