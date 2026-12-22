using Dapper;
using Microsoft.Extensions.Logging;

namespace CodeControl.Storage.Sqlite;

/// <summary>
/// Cria e atualiza o schema do config.db. Cada migração tem um número e é aplicada uma única vez,
/// dentro de uma transação. Nunca apaga dados: migrações só criam ou alteram estruturas.
/// </summary>
public sealed partial class ConfigDatabaseMigrator(ConfigDatabase database, ILogger<ConfigDatabaseMigrator> logger)
{
    private static readonly (int Version, string Description, string Sql)[] Migrations =
    [
        (1, "Schema inicial: usuários, acessos, auditoria, configurações, dispositivos e variáveis", """
            CREATE TABLE Users (
                Id TEXT NOT NULL PRIMARY KEY,
                UserName TEXT NOT NULL,
                NormalizedUserName TEXT NOT NULL UNIQUE,
                FullName TEXT NOT NULL,
                Role TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                Active INTEGER NOT NULL,
                FailedLoginCount INTEGER NOT NULL DEFAULT 0,
                LockedUntil TEXT NULL,
                CreatedAt TEXT NOT NULL,
                LastLoginAt TEXT NULL
            );

            CREATE TABLE AccessLog (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp TEXT NOT NULL,
                UserName TEXT NOT NULL,
                Success INTEGER NOT NULL,
                Reason TEXT NULL,
                Machine TEXT NULL
            );

            CREATE TABLE AuditLog (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp TEXT NOT NULL,
                UserName TEXT NULL,
                Action TEXT NOT NULL,
                EntityType TEXT NOT NULL,
                EntityId TEXT NULL,
                Details TEXT NULL
            );

            CREATE TABLE Settings (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );

            CREATE TABLE Devices (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Description TEXT NULL,
                Manufacturer TEXT NULL,
                Model TEXT NULL,
                Location TEXT NULL,
                GroupName TEXT NULL,
                Protocol TEXT NOT NULL,
                ConnectionSettings TEXT NULL,
                PollingIntervalMs INTEGER NOT NULL,
                TimeoutMs INTEGER NOT NULL,
                RetryCount INTEGER NOT NULL,
                ReconnectIntervalMs INTEGER NOT NULL,
                Enabled INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE Variables (
                Id TEXT NOT NULL PRIMARY KEY,
                DeviceId TEXT NOT NULL REFERENCES Devices(Id) ON DELETE CASCADE,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL,
                Description TEXT NULL,
                GroupName TEXT NULL,
                DataType TEXT NOT NULL,
                Address TEXT NULL,
                Unit TEXT NULL,
                Decimals INTEGER NOT NULL,
                MinValue REAL NULL,
                MaxValue REAL NULL,
                AcquisitionIntervalMs INTEGER NULL,
                StorageIntervalMs INTEGER NULL,
                ScalingMode TEXT NOT NULL,
                Factor REAL NOT NULL,
                Offset REAL NOT NULL,
                RawMin REAL NOT NULL,
                RawMax REAL NOT NULL,
                EngineeringMin REAL NOT NULL,
                EngineeringMax REAL NOT NULL,
                Deadband REAL NOT NULL,
                StaleTimeoutMs INTEGER NULL,
                Enabled INTEGER NOT NULL,
                StoreHistory INTEGER NOT NULL,
                AllowWrite INTEGER NOT NULL,
                AlarmsEnabled INTEGER NOT NULL,
                StorageTargets TEXT NULL,
                Simulation TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                UNIQUE (DeviceId, NormalizedName)
            );

            CREATE INDEX IX_Variables_DeviceId ON Variables(DeviceId);
            CREATE INDEX IX_AccessLog_Timestamp ON AccessLog(Timestamp);
            CREATE INDEX IX_AuditLog_Timestamp ON AuditLog(Timestamp);
            """),
        (2, "MQTT: conexões com brokers externos, republicações e configuração por protocolo nas variáveis", """
            ALTER TABLE Variables ADD COLUMN ProtocolSettings TEXT NULL;

            CREATE TABLE MqttConnections (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Host TEXT NOT NULL,
                Port INTEGER NOT NULL,
                ClientId TEXT NULL,
                UserName TEXT NULL,
                ProtectedPassword TEXT NULL,
                UseTls INTEGER NOT NULL,
                CaCertificatePath TEXT NULL,
                ClientCertificatePath TEXT NULL,
                ProtectedClientCertificatePassword TEXT NULL,
                AllowUntrustedCertificate INTEGER NOT NULL,
                KeepAliveSeconds INTEGER NOT NULL,
                CleanSession INTEGER NOT NULL,
                Qos INTEGER NOT NULL,
                AutoReconnect INTEGER NOT NULL,
                ProtocolVersion TEXT NOT NULL,
                Enabled INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE MqttPublications (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                ConnectionId TEXT NULL,
                VariableIds TEXT NOT NULL,
                TopicTemplate TEXT NOT NULL,
                Qos INTEGER NOT NULL,
                Retain INTEGER NOT NULL,
                TriggerMode TEXT NOT NULL,
                IntervalMs INTEGER NOT NULL,
                Format TEXT NOT NULL,
                Template TEXT NULL,
                PublishBadQuality INTEGER NOT NULL,
                Enabled INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """),
        (3, "Armazenamento: política por variável, bancos externos, tabelas personalizadas, histórico de schema e buffer offline MQTT", """
            ALTER TABLE Variables ADD COLUMN StorageSettings TEXT NULL;
            ALTER TABLE MqttPublications ADD COLUMN BufferOffline INTEGER NOT NULL DEFAULT 0;

            CREATE TABLE ExternalDatabases (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Kind TEXT NOT NULL,
                Enabled INTEGER NOT NULL,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE StorageTables (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                DestinationId TEXT NULL,
                Enabled INTEGER NOT NULL,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE SchemaChanges (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp TEXT NOT NULL,
                Target TEXT NOT NULL,
                TableName TEXT NOT NULL,
                Statements TEXT NOT NULL,
                UserName TEXT NULL
            );

            CREATE INDEX IX_SchemaChanges_Timestamp ON SchemaChanges(Timestamp);
            """),
        (4, "Dashboards personalizados", """
            CREATE TABLE Dashboards (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                SortOrder INTEGER NOT NULL,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """),
        (5, "Alarmes e grupos de notificação", """
            CREATE TABLE Alarms (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE NotificationGroups (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """),
        (6, "Grupos de usuários com permissões granulares e troca obrigatória de senha", """
            ALTER TABLE Users ADD COLUMN GroupId TEXT NULL;
            ALTER TABLE Users ADD COLUMN MustChangePassword INTEGER NOT NULL DEFAULT 0;

            CREATE TABLE UserGroups (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """),
        (7, "Relatórios programados", """
            CREATE TABLE Reports (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                NormalizedName TEXT NOT NULL UNIQUE,
                Definition TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """),
    ];

    public static int LatestVersion => Migrations[^1].Version;

    /// <summary>Aplica as migrações pendentes. Retorna a versão final do schema.</summary>
    public int Migrate()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(database.DatabasePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = database.Open();

        // WAL: leitores não bloqueiam o escritor, importante com aquisição e interface acessando ao mesmo tempo.
        connection.Execute("PRAGMA journal_mode=WAL;");
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS SchemaVersions (
                Version INTEGER NOT NULL PRIMARY KEY,
                Description TEXT NOT NULL,
                AppliedAt TEXT NOT NULL
            );
            """);

        var current = connection.ExecuteScalar<long?>("SELECT MAX(Version) FROM SchemaVersions;") ?? 0;
        if (current > LatestVersion)
        {
            throw new InvalidOperationException(
                $"O banco de configurações está na versão {current}, mais nova que a suportada por este software ({LatestVersion}). " +
                "Atualize o CodeControl DataHub.");
        }

        foreach (var (version, description, sql) in Migrations.Where(m => m.Version > current))
        {
            using var transaction = connection.BeginTransaction();
            connection.Execute(sql, transaction: transaction);
            connection.Execute(
                "INSERT INTO SchemaVersions (Version, Description, AppliedAt) VALUES (@version, @description, @appliedAt);",
                new { version, description, appliedAt = DateTimeOffset.UtcNow.ToString("O") },
                transaction);
            transaction.Commit();
            LogMigration(logger, version, description);
        }

        return LatestVersion;
    }

    /// <summary>Verifica a integridade do arquivo (PRAGMA quick_check).</summary>
    public bool CheckIntegrity()
    {
        using var connection = database.Open();
        return string.Equals(connection.ExecuteScalar<string>("PRAGMA quick_check;"), "ok", StringComparison.OrdinalIgnoreCase);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Banco de configurações migrado para a versão {Version}: {Description}.")]
    private static partial void LogMigration(ILogger logger, int version, string description);
}
