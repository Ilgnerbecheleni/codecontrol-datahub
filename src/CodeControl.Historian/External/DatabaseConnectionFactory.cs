using System.Data.Common;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Storage;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace CodeControl.Historian.External;

/// <summary>
/// Monta a conexão de cada banco a partir do cadastro. A senha só é aberta aqui, na hora de conectar,
/// e nunca entra em mensagens de erro ou logs (as mensagens dos drivers não incluem a senha).
/// </summary>
public sealed class DatabaseConnectionFactory(ISecretProtector secrets)
{
    public const string ApplicationName = "CodeControl DataHub";

    public DbConnection Create(ExternalDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        var password = database.ProtectedPassword is { Length: > 0 } protectedPassword ? secrets.Unprotect(protectedPassword) : null;
        return database.Kind switch
        {
            ExternalDatabaseKind.SqlServer => CreateSqlServer(database, password),
            ExternalDatabaseKind.MySql or ExternalDatabaseKind.MariaDb => CreateMySql(database, password),
            _ => CreatePostgreSql(database, password),
        };
    }

    private static SqlConnection CreateSqlServer(ExternalDatabase d, string? password)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{d.Host.Trim()},{d.Port}",
            InitialCatalog = d.Database,
            ConnectTimeout = d.TimeoutSeconds,
            CommandTimeout = d.TimeoutSeconds,
            ApplicationName = ApplicationName,
            Encrypt = d.UseTls ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = d.TrustServerCertificate,
        };
        if (d.IntegratedSecurity)
        {
            builder.IntegratedSecurity = true;
        }
        else
        {
            builder.UserID = d.UserName ?? string.Empty;
            builder.Password = password ?? string.Empty;
        }

        return new SqlConnection(builder.ConnectionString);
    }

    private static MySqlConnection CreateMySql(ExternalDatabase d, string? password)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = d.Host.Trim(),
            Port = (uint)d.Port,
            Database = d.Database,
            UserID = d.UserName ?? string.Empty,
            Password = password ?? string.Empty,
            ConnectionTimeout = (uint)d.TimeoutSeconds,
            DefaultCommandTimeout = (uint)d.TimeoutSeconds,
            ApplicationName = ApplicationName,

            // Linhas realmente afetadas: um reenvio ignorado (registro já gravado) conta 0, como nos outros bancos.
            UseAffectedRows = true,
            SslMode = d.UseTls ? (d.TrustServerCertificate ? MySqlSslMode.Required : MySqlSslMode.VerifyFull) : MySqlSslMode.Preferred,
        };
        return new MySqlConnection(builder.ConnectionString);
    }

    private static NpgsqlConnection CreatePostgreSql(ExternalDatabase d, string? password)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = d.Host.Trim(),
            Port = d.Port,
            Database = d.Database,
            Username = d.UserName,
            Password = password,
            Timeout = d.TimeoutSeconds,
            CommandTimeout = d.TimeoutSeconds,
            ApplicationName = ApplicationName,
            SslMode = d.UseTls ? (d.TrustServerCertificate ? SslMode.Require : SslMode.VerifyFull) : SslMode.Prefer,
        };
        return new NpgsqlConnection(builder.ConnectionString);
    }
}
