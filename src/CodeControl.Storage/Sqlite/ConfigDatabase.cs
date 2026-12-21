using Microsoft.Data.Sqlite;

namespace CodeControl.Storage.Sqlite;

public sealed class ConfigDatabaseOptions
{
    /// <summary>Caminho completo do config.db.</summary>
    public required string DatabasePath { get; init; }
}

/// <summary>
/// Acesso ao banco de configurações (config.db).
/// O Microsoft.Data.Sqlite não tem I/O assíncrono de verdade: os métodos "Async" rodam de forma síncrona.
/// Por isso toda operação passa por <see cref="RunAsync{T}"/>, que a executa no thread pool e
/// garante que nenhuma consulta trave a thread da interface.
/// </summary>
public sealed class ConfigDatabase(ConfigDatabaseOptions options)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = options.DatabasePath,
        ForeignKeys = true,
        Pooling = true,
        DefaultTimeout = 30,
    }.ToString();

    public string DatabasePath => options.DatabasePath;

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public Task<T> RunAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct = default) =>
        Task.Run(
            () =>
            {
                using var connection = Open();
                return work(connection);
            },
            ct);

    public Task RunAsync(Action<SqliteConnection> work, CancellationToken ct = default) =>
        Task.Run(
            () =>
            {
                using var connection = Open();
                work(connection);
            },
            ct);
}
