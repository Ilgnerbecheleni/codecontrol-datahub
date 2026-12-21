using CodeControl.DataHub.Infrastructure;
using CodeControl.DataHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace CodeControl.DataHub.Infrastructure.Tests.Persistence;

/// <summary>Cria bancos isolados (um por teste) já com as migrations aplicadas.</summary>
public interface IDatabaseFixture
{
    Task<TestDatabase> CreateDatabaseAsync();
}

public sealed class TestDatabase(PersistenceOptions options) : IDbContextFactory<DataHubDbContext>
{
    public PersistenceOptions Options { get; } = options;

    public DataHubDbContext CreateDbContext()
    {
        var builder = new DbContextOptionsBuilder<DataHubDbContext>();
        DependencyInjection.ConfigureProvider(builder, Options);
        return new DataHubDbContext(builder.Options);
    }
}

public sealed class SqliteFixture : IDatabaseFixture, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("datahub-tests-").FullName;

    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var db = new TestDatabase(new PersistenceOptions
        {
            Provider = DatabaseProvider.Sqlite,
            ConnectionString = $"Data Source={Path.Combine(_directory, $"{Guid.NewGuid():N}.db")};Pooling=False",
        });
        await using var context = db.CreateDbContext();
        await context.Database.MigrateAsync();
        return db;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}

/// <summary>PostgreSQL real em container (Testcontainers). Um database novo por teste no mesmo container.</summary>
public sealed class PostgresFixture : IDatabaseFixture, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string? UnavailableReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _container.StartAsync();
        }
#pragma warning disable CA1031 // sem Docker, os testes de Postgres são pulados (não falham)
        catch (Exception ex)
#pragma warning restore CA1031
        {
            UnavailableReason = $"Docker indisponível para o PostgreSQL: {ex.Message}";
        }
    }

    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        Assert.SkipWhen(UnavailableReason is not null, UnavailableReason ?? string.Empty);
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = $"datahub_{Guid.NewGuid():N}",
        };
        var db = new TestDatabase(new PersistenceOptions { Provider = DatabaseProvider.Postgres, ConnectionString = builder.ConnectionString });
        await using var context = db.CreateDbContext();
        await context.Database.MigrateAsync(); // cria o database e aplica as migrations
        return db;
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
