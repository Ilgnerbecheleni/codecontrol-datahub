using CodeControl.DataHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeControl.DataHub.Infrastructure.Tests.Persistence;

/// <summary>A escolha do banco é feita só pela configuração.</summary>
public class ProviderSelectionTests
{
    [Theory]
    [InlineData(null, null, "Microsoft.EntityFrameworkCore.Sqlite")] // padrão
    [InlineData("Postgres", "Host=db;Database=datahub;Username=app", "Npgsql.EntityFrameworkCore.PostgreSQL")]
    public void ProviderComesFromConfiguration(string? provider, string? connectionString, string expected)
    {
        var settings = new Dictionary<string, string?>();
        if (provider is not null)
        {
            settings["DataHub:Persistence:Provider"] = provider;
            settings["DataHub:Persistence:ConnectionString"] = connectionString;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var services = new ServiceCollection().AddLogging().AddDataHubPersistence(configuration).BuildServiceProvider();
        using var scope = services.CreateScope();

        scope.ServiceProvider.GetRequiredService<DataHubDbContext>().Database.ProviderName.ShouldBe(expected);
    }
}
