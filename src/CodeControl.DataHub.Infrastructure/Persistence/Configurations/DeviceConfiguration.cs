using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeControl.DataHub.Infrastructure.Persistence.Configurations;

/// <summary>
/// Mapeamento do agregado Device sem poluir o domínio com atributos de EF.
/// Campos privados (_variables, _metadata) são mapeados por nome.
/// </summary>
internal sealed class DeviceConfiguration : IEntityTypeConfiguration<Device>
{
    public const string NormalizedName = "NormalizedName";

    public void Configure(EntityTypeBuilder<Device> builder)
    {
        builder.ToTable("devices");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).HasConversion(id => id.Value, value => new DeviceId(value)).ValueGeneratedNever();
        builder.Property(d => d.Name).HasMaxLength(Device.MaxNameLength).IsRequired();
        builder.Property(d => d.Type).HasMaxLength(Device.MaxTypeLength).IsRequired();
        builder.Property(d => d.Protocol).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.ReadInterval);

        // Unicidade sem diferenciar maiúsculas, igual nos dois bancos: coluna normalizada + índice único.
        builder.Property<string>(NormalizedName).HasMaxLength(Device.MaxNameLength).IsRequired();
        builder.HasIndex(NormalizedName).IsUnique();

        builder.Property(d => d.Connection)
            .HasColumnName("ConnectionJson")
            .HasConversion(
                c => c == null ? null : PersistedJson.Serialize(c),
                json => json == null ? null : PersistedJson.DeserializeConnection(json));

        builder.Ignore(d => d.Metadata);
        builder.Property<Dictionary<string, string>>("_metadata")
            .HasColumnName("MetadataJson")
            .HasConversion(
                m => PersistedJson.Serialize(m),
                json => PersistedJson.DeserializeMetadata(json),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    m => m.Count,
                    m => new Dictionary<string, string>(m, StringComparer.OrdinalIgnoreCase)));

        builder.HasMany(d => d.Variables)
            .WithOne()
            .HasForeignKey("DeviceId")
            .IsRequired() // variável removida da coleção é apagada (não fica órfã)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(d => d.Variables).HasField("_variables").UsePropertyAccessMode(PropertyAccessMode.Field).AutoInclude();
    }
}

internal sealed class VariableConfiguration : IEntityTypeConfiguration<Variable>
{
    public void Configure(EntityTypeBuilder<Variable> builder)
    {
        builder.ToTable("variables");
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Id).HasConversion(id => id.Value, value => new VariableId(value)).ValueGeneratedNever();
        builder.Property(v => v.Name).HasMaxLength(100).IsRequired();
        builder.Property(v => v.Unit).HasMaxLength(20);
        builder.Property(v => v.DataType).HasConversion<string>().HasMaxLength(20);
        builder.Property(v => v.Access).HasConversion<string>().HasMaxLength(20);
        builder.Property(v => v.Address)
            .HasColumnName("AddressJson")
            .HasConversion(a => PersistedJson.Serialize(a), json => PersistedJson.DeserializeAddress(json))
            .IsRequired();
        builder.ComplexProperty(v => v.Scaling, s =>
        {
            s.Property(x => x.Factor).HasColumnName("ScaleFactor");
            s.Property(x => x.Offset).HasColumnName("ScaleOffset");
            s.Ignore(x => x.IsIdentity);
        });
        builder.HasIndex("DeviceId");
    }
}

internal sealed class ReadingConfiguration : IEntityTypeConfiguration<ReadingRow>
{
    public void Configure(EntityTypeBuilder<ReadingRow> builder)
    {
        builder.ToTable("readings");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedOnAdd();
        builder.Property(r => r.ValueKind).HasConversion<byte>();
        builder.Property(r => r.Quality).HasConversion<byte>();
        builder.Property(r => r.TextValue).HasMaxLength(500);

        // Consulta principal: uma variável (ou um device) num período.
        builder.HasIndex(r => new { r.DeviceId, r.VariableId, r.ReceivedAt });
        // Limpeza por retenção.
        builder.HasIndex(r => r.ReceivedAt);
    }
}
