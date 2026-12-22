using CodeControl.Core.Common;

namespace CodeControl.Core.Storage;

public enum ExternalDatabaseKind
{
    SqlServer,
    MySql,
    MariaDb,
    PostgreSql,
}

/// <summary>O que fazer quando o buffer offline de um destino enche.</summary>
public enum BufferFullPolicy
{
    /// <summary>Descarta os registros mais antigos do buffer. Cada descarte é contado e registrado em log.</summary>
    DiscardOldest,

    /// <summary>Recusa os registros novos para este destino. Cada recusa é contada e registrada em log.</summary>
    RejectNew,
}

public static class ExternalDatabaseKindExtensions
{
    public static string DisplayName(this ExternalDatabaseKind kind) => kind switch
    {
        ExternalDatabaseKind.SqlServer => "Microsoft SQL Server",
        ExternalDatabaseKind.MySql => "MySQL",
        ExternalDatabaseKind.MariaDb => "MariaDB",
        _ => "PostgreSQL",
    };

    public static int DefaultPort(this ExternalDatabaseKind kind) => kind switch
    {
        ExternalDatabaseKind.SqlServer => 1433,
        ExternalDatabaseKind.MySql or ExternalDatabaseKind.MariaDb => 3306,
        _ => 5432,
    };

    /// <summary>Schema usado quando o campo fica vazio. No MySQL/MariaDB o schema é o próprio banco.</summary>
    public static string? DefaultSchema(this ExternalDatabaseKind kind) => kind switch
    {
        ExternalDatabaseKind.SqlServer => "dbo",
        ExternalDatabaseKind.PostgreSql => "public",
        _ => null,
    };

    public static bool SupportsIntegratedSecurity(this ExternalDatabaseKind kind) => kind == ExternalDatabaseKind.SqlServer;
}

/// <summary>
/// Conexão com um banco externo (seção 16). Cada conexão é um destino independente, com buffer offline
/// próprio (seção 19): a falha de um banco não interrompe a aquisição nem os outros destinos.
/// Nasce desabilitada: o operador cria/verifica a estrutura e então habilita.
/// </summary>
public sealed class ExternalDatabase
{
    public const int MaxNameLength = 100;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public ExternalDatabaseKind Kind { get; set; } = ExternalDatabaseKind.PostgreSql;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 5432;

    public string Database { get; set; } = string.Empty;

    public string? UserName { get; set; }

    /// <summary>Senha protegida (DPAPI/AES-GCM). Nunca exportada nem registrada em log.</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>Autenticação integrada do Windows (só SQL Server). Usa a conta do serviço.</summary>
    public bool IntegratedSecurity { get; set; }

    public bool UseTls { get; set; }

    /// <summary>Aceita certificado do servidor sem cadeia válida (somente laboratório).</summary>
    public bool TrustServerCertificate { get; set; }

    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>Intervalo entre envios de lotes ao banco.</summary>
    public int WriteIntervalMs { get; set; } = 5_000;

    public int BatchSize { get; set; } = 500;

    public bool AutoReconnect { get; set; } = true;

    /// <summary>Schema de destino. Vazio = padrão do banco (dbo/public); ignorado no MySQL/MariaDB.</summary>
    public string? Schema { get; set; }

    /// <summary>Tabela de variáveis do modelo normalizado (modelo A).</summary>
    public string VariablesTable { get; set; } = "Variables";

    /// <summary>Tabela de históricos do modelo normalizado (modelo A).</summary>
    public string HistoryTable { get; set; } = "History";

    public long BufferMaxRecords { get; set; } = 1_000_000;

    public int BufferRetentionHours { get; set; } = 168;

    /// <summary>Velocidade de recuperação: registros por segundo ao esvaziar o buffer depois de uma queda.</summary>
    public int RecoveryRecordsPerSecond { get; set; } = 2_000;

    public BufferFullPolicy BufferFullPolicy { get; set; } = BufferFullPolicy.DiscardOldest;

    /// <summary>Alerta quando o buffer passa deste percentual da capacidade.</summary>
    public int CapacityAlertPercent { get; set; } = 80;

    public bool Enabled { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string EffectiveSchema => string.IsNullOrWhiteSpace(Schema) ? Kind.DefaultSchema() ?? Database : Schema.Trim();

    public string Endpoint => $"{Kind.DisplayName()} {Host}:{Port}/{Database}";

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return Error.Validation(nameof(Name), "Informe o nome da conexão.");
        }
        else if (Name.Trim().Length > MaxNameLength)
        {
            yield return Error.Validation(nameof(Name), $"O nome deve ter no máximo {MaxNameLength} caracteres.");
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            yield return Error.Validation(nameof(Host), "Informe o servidor (IP ou nome).");
        }
        else if (Host.Trim().Length > 253 || Host.Trim().Contains(' ', StringComparison.Ordinal) || Host.Contains(';', StringComparison.Ordinal))
        {
            yield return Error.Validation(nameof(Host), "Informe só o IP ou nome do servidor, sem espaços nem ';'.");
        }

        if (Port is < 1 or > 65535)
        {
            yield return Error.Validation(nameof(Port), "A porta deve ficar entre 1 e 65535.");
        }

        if (!SqlIdentifier.IsValid(Database))
        {
            yield return Error.Validation(nameof(Database), SqlIdentifier.Rule("O nome do banco"));
        }

        if (!string.IsNullOrWhiteSpace(Schema) && !SqlIdentifier.IsValid(Schema))
        {
            yield return Error.Validation(nameof(Schema), SqlIdentifier.Rule("O schema"));
        }

        if (!SqlIdentifier.IsValid(VariablesTable))
        {
            yield return Error.Validation(nameof(VariablesTable), SqlIdentifier.Rule("A tabela de variáveis"));
        }

        if (!SqlIdentifier.IsValid(HistoryTable))
        {
            yield return Error.Validation(nameof(HistoryTable), SqlIdentifier.Rule("A tabela de históricos"));
        }
        else if (string.Equals(HistoryTable, VariablesTable, StringComparison.OrdinalIgnoreCase))
        {
            yield return Error.Validation(nameof(HistoryTable), "As tabelas de variáveis e de históricos devem ter nomes diferentes.");
        }

        if (IntegratedSecurity && !Kind.SupportsIntegratedSecurity())
        {
            yield return Error.Validation(nameof(IntegratedSecurity), "Autenticação integrada só existe no SQL Server.");
        }

        if (!IntegratedSecurity && string.IsNullOrWhiteSpace(UserName))
        {
            yield return Error.Validation(nameof(UserName), "Informe o usuário do banco.");
        }

        if (TimeoutSeconds is < 1 or > 300)
        {
            yield return Error.Validation(nameof(TimeoutSeconds), "O timeout deve ficar entre 1 e 300 segundos.");
        }

        if (WriteIntervalMs is < 200 or > 3_600_000)
        {
            yield return Error.Validation(nameof(WriteIntervalMs), "O intervalo de gravação deve ficar entre 200 ms e 1 hora.");
        }

        if (BatchSize is < 1 or > 10_000)
        {
            yield return Error.Validation(nameof(BatchSize), "O lote deve ter entre 1 e 10.000 registros.");
        }

        if (BufferMaxRecords is < 1_000 or > 1_000_000_000)
        {
            yield return Error.Validation(nameof(BufferMaxRecords), "O buffer deve comportar entre 1.000 e 1 bilhão de registros.");
        }

        if (BufferRetentionHours is < 1 or > 24 * 365)
        {
            yield return Error.Validation(nameof(BufferRetentionHours), "A retenção do buffer deve ficar entre 1 hora e 1 ano.");
        }

        if (RecoveryRecordsPerSecond is < 10 or > 1_000_000)
        {
            yield return Error.Validation(nameof(RecoveryRecordsPerSecond), "A velocidade de recuperação deve ficar entre 10 e 1.000.000 registros/s.");
        }

        if (CapacityAlertPercent is < 10 or > 100)
        {
            yield return Error.Validation(nameof(CapacityAlertPercent), "O alerta de capacidade deve ficar entre 10 e 100 %.");
        }
    }
}
