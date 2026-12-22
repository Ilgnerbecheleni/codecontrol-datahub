using System.Data.Common;
using System.Text;
using CodeControl.Core.Storage;
using Dapper;

namespace CodeControl.Historian.External;

/// <summary>
/// Diferenças de SQL entre os bancos suportados. Todo nome vem de <see cref="SqlIdentifier"/> (já validado) e ainda
/// é delimitado aqui; valores sempre vão como parâmetros. Nenhum comando é montado com texto livre do usuário.
/// </summary>
public abstract class SqlDialect
{
    public abstract string Name { get; }

    /// <summary>Palavra entre ALTER TABLE e a definição da coluna.</summary>
    protected virtual string AddColumnKeyword => "ADD COLUMN";

    public abstract string Quote(string identifier);

    public string Qualify(string? schema, string table) =>
        string.IsNullOrEmpty(schema) ? Quote(table) : $"{Quote(schema)}.{Quote(table)}";

    public abstract string TypeName(ColumnKind kind);

    /// <summary>Converte o valor para o tipo de parâmetro que o driver espera.</summary>
    public virtual object? ToParameter(ColumnKind kind, object? value) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset t => t.UtcDateTime,
        _ => value,
    };

    public virtual IReadOnlyList<string> CreateTable(string? schema, TableSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var sql = new StringBuilder();
        sql.Append("CREATE TABLE ").Append(Qualify(schema, spec.Name)).Append(" (");
        sql.AppendJoin(", ", spec.Columns.Select(ColumnDefinition));
        if (spec.Columns.All(c => c.Kind != ColumnKind.AutoKey))
        {
            sql.Append(", ").Append(PrimaryKeyClause(spec));
        }

        sql.Append(')');
        var statements = new List<string> { sql.ToString() };
        statements.AddRange(spec.Indexes.Select(index => CreateIndex(schema, spec.Name, index)));
        return statements;
    }

    public string AddColumn(string? schema, string table, ColumnSpec column) =>
        $"ALTER TABLE {Qualify(schema, table)} {AddColumnKeyword} {ColumnDefinition(column with { Nullable = true })}";

    public virtual string CreateIndex(string? schema, string table, IndexSpec index)
    {
        ArgumentNullException.ThrowIfNull(index);
        return $"CREATE INDEX {Quote(index.Name)} ON {Qualify(schema, table)} ({string.Join(", ", index.Columns.Select(Quote))})";
    }

    /// <summary>Colunas existentes (tabela → coluna → tipo), sem diferenciar maiúsculas.</summary>
    public abstract Task<Dictionary<string, Dictionary<string, string>>> ReadColumnsAsync(DbConnection connection, string? schema, IReadOnlyCollection<string> tables, CancellationToken ct);

    public virtual async Task<IReadOnlyList<string>> ListTablesAsync(DbConnection connection, string? schema, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME",
            new { schema },
            cancellationToken: ct)).ConfigureAwait(false);
        return rows.ToList();
    }

    public virtual string SelectLatest(string? schema, string table, int rows, string? orderBy) =>
        $"SELECT * FROM {Qualify(schema, table)}{(orderBy is null ? string.Empty : $" ORDER BY {Quote(orderBy)} DESC")} LIMIT {rows}";

    /// <summary>INSERT que ignora um registro já gravado (mesma chave): reenvio após falha não duplica dados.</summary>
    public abstract string InsertIdempotent(string? schema, string table, IReadOnlyList<string> columns, string key);

    /// <summary>Insere ou atualiza uma linha pela chave (cadastro de variáveis do modelo A).</summary>
    public abstract string Upsert(string? schema, string table, IReadOnlyList<string> columns, string key);

    public abstract bool IsCompatible(string existingType, ColumnKind kind);

    protected string ColumnDefinition(ColumnSpec column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.Kind == ColumnKind.AutoKey)
        {
            return $"{Quote(column.Name)} {TypeName(ColumnKind.AutoKey)}";
        }

        return $"{Quote(column.Name)} {TypeName(column.Kind)} {(column.Nullable ? "NULL" : "NOT NULL")}";
    }

    protected virtual string PrimaryKeyClause(TableSpec spec) =>
        $"CONSTRAINT {Quote($"PK_{spec.Name}")} PRIMARY KEY ({Quote(spec.PrimaryKey)})";

    protected static string Params(IReadOnlyList<string> columns) => string.Join(", ", columns.Select((_, i) => $"@p{i}"));

    protected static bool TypeIn(string existing, params string[] names) =>
        names.Any(n => existing.StartsWith(n, StringComparison.OrdinalIgnoreCase));

    protected static Dictionary<string, Dictionary<string, string>> Group(IEnumerable<(string Table, string Column, string Type)> rows)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (table, column, type) in rows)
        {
            if (!result.TryGetValue(table, out var columns))
            {
                columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                result[table] = columns;
            }

            columns[column] = type;
        }

        return result;
    }

    protected static async Task<Dictionary<string, Dictionary<string, string>>> ReadInformationSchemaAsync(DbConnection connection, string? schema, IReadOnlyCollection<string> tables, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(string, string, string)>(new CommandDefinition(
            "SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME IN @tables",
            new { schema, tables },
            cancellationToken: ct)).ConfigureAwait(false);
        return Group(rows);
    }
}

public sealed class SqlServerDialect : SqlDialect
{
    public static readonly SqlServerDialect Instance = new();

    public override string Name => "SQL Server";

    protected override string AddColumnKeyword => "ADD";

    public override string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    public override string TypeName(ColumnKind kind) => kind switch
    {
        ColumnKind.Uuid => "uniqueidentifier",
        ColumnKind.Timestamp => "datetime2(3)",
        ColumnKind.Real => "float",
        ColumnKind.Integer => "bigint",
        ColumnKind.Boolean => "bit",
        ColumnKind.Text => "nvarchar(1024)",
        ColumnKind.ShortText => "nvarchar(200)",
        _ => "bigint IDENTITY(1,1) PRIMARY KEY",
    };

    /// <summary>Chave primária não clusterizada: UUID aleatório como índice clusterizado fragmentaria a tabela.</summary>
    protected override string PrimaryKeyClause(TableSpec spec) =>
        $"CONSTRAINT {Quote($"PK_{spec.Name}")} PRIMARY KEY NONCLUSTERED ({Quote(spec.PrimaryKey)})";

    public override string CreateIndex(string? schema, string table, IndexSpec index)
    {
        ArgumentNullException.ThrowIfNull(index);
        return $"CREATE CLUSTERED INDEX {Quote(index.Name)} ON {Qualify(schema, table)} ({string.Join(", ", index.Columns.Select(Quote))})";
    }

    public override Task<Dictionary<string, Dictionary<string, string>>> ReadColumnsAsync(DbConnection connection, string? schema, IReadOnlyCollection<string> tables, CancellationToken ct) =>
        ReadInformationSchemaAsync(connection, schema, tables, ct);

    public override string SelectLatest(string? schema, string table, int rows, string? orderBy) =>
        $"SELECT TOP ({rows}) * FROM {Qualify(schema, table)}{(orderBy is null ? string.Empty : $" ORDER BY {Quote(orderBy)} DESC")}";

    public override string InsertIdempotent(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var keyIndex = IndexOf(columns, key);
        return $"INSERT INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) SELECT {Params(columns)} " +
               $"WHERE NOT EXISTS (SELECT 1 FROM {Qualify(schema, table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Quote(key)} = @p{keyIndex})";
    }

    public override string Upsert(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var keyIndex = IndexOf(columns, key);
        var sets = string.Join(", ", columns.Select((c, i) => (c, i)).Where(x => x.i != keyIndex).Select(x => $"{Quote(x.c)} = @p{x.i}"));
        return $"UPDATE {Qualify(schema, table)} WITH (UPDLOCK, HOLDLOCK) SET {sets} WHERE {Quote(key)} = @p{keyIndex}; " +
               $"IF @@ROWCOUNT = 0 INSERT INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)});";
    }

    public override bool IsCompatible(string existingType, ColumnKind kind) => kind switch
    {
        ColumnKind.Uuid => TypeIn(existingType, "uniqueidentifier"),
        ColumnKind.Timestamp => TypeIn(existingType, "datetime2", "datetime", "datetimeoffset"),
        ColumnKind.Real => TypeIn(existingType, "float", "real", "decimal", "numeric"),
        ColumnKind.Integer => TypeIn(existingType, "bigint", "int", "smallint", "tinyint", "decimal", "numeric"),
        ColumnKind.Boolean => TypeIn(existingType, "bit", "tinyint", "smallint", "int"),
        _ => TypeIn(existingType, "nvarchar", "varchar", "nchar", "char", "ntext", "text"),
    };

    internal static int IndexOf(IReadOnlyList<string> columns, string key)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i], key, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new ArgumentException($"A coluna chave '{key}' não está na lista.", nameof(key));
    }
}

public sealed class PostgreSqlDialect : SqlDialect
{
    public static readonly PostgreSqlDialect Instance = new();

    public override string Name => "PostgreSQL";

    public override string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    public override string TypeName(ColumnKind kind) => kind switch
    {
        ColumnKind.Uuid => "uuid",
        ColumnKind.Timestamp => "timestamp(3) with time zone",
        ColumnKind.Real => "double precision",
        ColumnKind.Integer => "bigint",
        ColumnKind.Boolean => "boolean",
        ColumnKind.Text => "varchar(1024)",
        ColumnKind.ShortText => "varchar(200)",
        _ => "bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY",
    };

    /// <summary>timestamptz no Npgsql exige DateTime em UTC (Kind = Utc).</summary>
    public override object? ToParameter(ColumnKind kind, object? value) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset t => DateTime.SpecifyKind(t.UtcDateTime, DateTimeKind.Utc),
        _ => value,
    };

    /// <summary>O Npgsql envia listas como array nativo: usa "= ANY(@tables)" em vez de "IN @tables".</summary>
    public override async Task<Dictionary<string, Dictionary<string, string>>> ReadColumnsAsync(DbConnection connection, string? schema, IReadOnlyCollection<string> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var rows = await connection.QueryAsync<(string, string, string)>(new CommandDefinition(
            "SELECT table_name, column_name, data_type FROM information_schema.columns WHERE table_schema = @schema AND table_name = ANY(@tables)",
            new { schema, tables = tables.ToArray() },
            cancellationToken: ct)).ConfigureAwait(false);
        return Group(rows);
    }

    public override string InsertIdempotent(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return $"INSERT INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)}) ON CONFLICT ({Quote(key)}) DO NOTHING";
    }

    public override string Upsert(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var sets = string.Join(", ", columns.Where(c => !string.Equals(c, key, StringComparison.OrdinalIgnoreCase)).Select(c => $"{Quote(c)} = EXCLUDED.{Quote(c)}"));
        return $"INSERT INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)}) ON CONFLICT ({Quote(key)}) DO UPDATE SET {sets}";
    }

    public override bool IsCompatible(string existingType, ColumnKind kind) => kind switch
    {
        ColumnKind.Uuid => TypeIn(existingType, "uuid"),
        ColumnKind.Timestamp => TypeIn(existingType, "timestamp"),
        ColumnKind.Real => TypeIn(existingType, "double precision", "real", "numeric"),
        ColumnKind.Integer => TypeIn(existingType, "bigint", "integer", "smallint", "numeric"),
        ColumnKind.Boolean => TypeIn(existingType, "boolean"),
        _ => TypeIn(existingType, "character varying", "text", "character"),
    };
}

/// <summary>MySQL e MariaDB (mesmo dialeto; o schema é o próprio banco).</summary>
public sealed class MySqlDialect : SqlDialect
{
    public static readonly MySqlDialect Instance = new();

    public override string Name => "MySQL/MariaDB";

    public override string Quote(string identifier) => $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";

    public override string TypeName(ColumnKind kind) => kind switch
    {
        ColumnKind.Uuid => "CHAR(36)",
        ColumnKind.Timestamp => "DATETIME(3)",
        ColumnKind.Real => "DOUBLE",
        ColumnKind.Integer => "BIGINT",
        ColumnKind.Boolean => "TINYINT(1)",
        ColumnKind.Text => "VARCHAR(1024)",
        ColumnKind.ShortText => "VARCHAR(200)",
        _ => "BIGINT AUTO_INCREMENT PRIMARY KEY",
    };

    /// <summary>UUID gravado como texto padrão (36 caracteres), legível em qualquer ferramenta.</summary>
    public override object? ToParameter(ColumnKind kind, object? value) => value switch
    {
        null => DBNull.Value,
        Guid g => g.ToString("D"),
        DateTimeOffset t => t.UtcDateTime,
        _ => value,
    };

    public override IReadOnlyList<string> CreateTable(string? schema, TableSpec spec)
    {
        // InnoDB e utf8mb4 explícitos: transações e qualquer caractere nos textos.
        var statements = base.CreateTable(schema, spec).ToList();
        statements[0] += " ENGINE=InnoDB DEFAULT CHARSET=utf8mb4";
        return statements;
    }

    public override Task<Dictionary<string, Dictionary<string, string>>> ReadColumnsAsync(DbConnection connection, string? schema, IReadOnlyCollection<string> tables, CancellationToken ct) =>
        ReadInformationSchemaAsync(connection, schema, tables, ct);

    public override string InsertIdempotent(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return $"INSERT INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)}) ON DUPLICATE KEY UPDATE {Quote(key)} = {Quote(key)}";
    }

    public override string Upsert(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);

        // VALUES(coluna) funciona no MySQL 5.7/8 e no MariaDB (a sintaxe "AS alias" do MySQL 8.0.19+ não existe no MariaDB).
        var sets = string.Join(", ", columns.Where(c => !string.Equals(c, key, StringComparison.OrdinalIgnoreCase)).Select(c => $"{Quote(c)} = VALUES({Quote(c)})"));
        return $"INSERT INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)}) ON DUPLICATE KEY UPDATE {sets}";
    }

    public override bool IsCompatible(string existingType, ColumnKind kind) => kind switch
    {
        ColumnKind.Uuid => TypeIn(existingType, "char", "varchar", "binary"),
        ColumnKind.Timestamp => TypeIn(existingType, "datetime", "timestamp"),
        ColumnKind.Real => TypeIn(existingType, "double", "float", "decimal"),
        ColumnKind.Integer => TypeIn(existingType, "bigint", "int", "mediumint", "smallint", "tinyint", "decimal"),
        ColumnKind.Boolean => TypeIn(existingType, "tinyint", "bit", "smallint", "int"),
        _ => TypeIn(existingType, "varchar", "char", "text", "mediumtext", "longtext"),
    };
}

/// <summary>Histórico local (history.db): tabelas personalizadas do modelo B.</summary>
public sealed class SqliteDialect : SqlDialect
{
    public static readonly SqliteDialect Instance = new();

    public override string Name => "SQLite";

    public override string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    public override string TypeName(ColumnKind kind) => kind switch
    {
        ColumnKind.Real => "REAL",
        ColumnKind.Integer or ColumnKind.Boolean => "INTEGER",
        ColumnKind.AutoKey => "INTEGER PRIMARY KEY",
        _ => "TEXT",
    };

    /// <summary>Data como texto UTC ordenável ("2026-12-21 10:00:00.000"), legível no Excel e em qualquer visualizador.</summary>
    public override object? ToParameter(ColumnKind kind, object? value) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset t => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture),
        Guid g => g.ToString("D"),
        bool b => b ? 1 : 0,
        _ => value,
    };

    public override async Task<Dictionary<string, Dictionary<string, string>>> ReadColumnsAsync(DbConnection connection, string? schema, IReadOnlyCollection<string> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var rows = new List<(string, string, string)>();
        foreach (var table in tables)
        {
            var columns = await connection.QueryAsync<(long Cid, string Name, string Type)>(new CommandDefinition(
                "SELECT cid, name, type FROM pragma_table_info(@table)", new { table }, cancellationToken: ct)).ConfigureAwait(false);
            rows.AddRange(columns.Select(c => (table, c.Name, c.Type)));
        }

        return Group(rows);
    }

    public override async Task<IReadOnlyList<string>> ListTablesAsync(DbConnection connection, string? schema, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name", cancellationToken: ct)).ConfigureAwait(false);
        return rows.ToList();
    }

    public override string InsertIdempotent(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return $"INSERT OR IGNORE INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)})";
    }

    public override string Upsert(string? schema, string table, IReadOnlyList<string> columns, string key)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return $"INSERT OR REPLACE INTO {Qualify(schema, table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({Params(columns)})";
    }

    public override bool IsCompatible(string existingType, ColumnKind kind) => kind switch
    {
        ColumnKind.Real => TypeIn(existingType, "REAL", "DOUBLE", "FLOAT", "NUMERIC"),
        ColumnKind.Integer or ColumnKind.Boolean or ColumnKind.AutoKey => TypeIn(existingType, "INT", "NUMERIC", "BOOL"),
        _ => TypeIn(existingType, "TEXT", "VARCHAR", "CHAR", "CLOB"),
    };
}

public static class SqlDialects
{
    public static SqlDialect For(ExternalDatabaseKind kind) => kind switch
    {
        ExternalDatabaseKind.SqlServer => SqlServerDialect.Instance,
        ExternalDatabaseKind.MySql or ExternalDatabaseKind.MariaDb => MySqlDialect.Instance,
        _ => PostgreSqlDialect.Instance,
    };
}
