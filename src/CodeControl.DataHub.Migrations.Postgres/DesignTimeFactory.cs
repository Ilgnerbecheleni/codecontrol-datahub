using CodeControl.DataHub.Infrastructure;
using CodeControl.DataHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CodeControl.DataHub.Migrations.Postgres;

/// <summary>
/// Usado só pelo "dotnet ef migrations add". A connection string aqui é fictícia e não é usada em produção:
/// gerar migrations não conecta no banco.
/// </summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<DataHubDbContext>
{
    public DataHubDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<DataHubDbContext>();
        DependencyInjection.ConfigureProvider(builder, new PersistenceOptions
        {
            Provider = DatabaseProvider.Postgres,
            ConnectionString = "Host=localhost;Database=datahub_design;Username=postgres;Password=postgres",
        });
        return new DataHubDbContext(builder.Options);
    }
}
