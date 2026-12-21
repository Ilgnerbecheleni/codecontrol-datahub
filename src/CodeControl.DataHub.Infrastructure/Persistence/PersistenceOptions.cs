namespace CodeControl.DataHub.Infrastructure.Persistence;

public enum DatabaseProvider
{
    /// <summary>Padrão: arquivo local, sem configuração adicional.</summary>
    Sqlite,
    Postgres,
}

/// <summary>Seção "DataHub:Persistence" do appsettings. Trocar de banco é só mudar Provider e ConnectionString.</summary>
public sealed class PersistenceOptions
{
    public const string SectionName = "DataHub:Persistence";

    public DatabaseProvider Provider { get; set; } = DatabaseProvider.Sqlite;

    /// <summary>
    /// Para Postgres, informe por variável de ambiente (DataHub__Persistence__ConnectionString),
    /// nunca no appsettings versionado.
    /// </summary>
    public string ConnectionString { get; set; } = "Data Source=data/datahub.db";

    public bool ApplyMigrationsOnStartup { get; set; } = true;
}
