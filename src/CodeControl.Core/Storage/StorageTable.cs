using CodeControl.Core.Common;

namespace CodeControl.Core.Storage;

/// <summary>Como preencher uma coluna quando a variável não tem leitura válida no momento da linha (seção 17).</summary>
public enum MissingValuePolicy
{
    /// <summary>Grava nulo. Nada é inventado.</summary>
    Null,

    /// <summary>Usa o último valor válido, se não for mais antigo que a idade máxima; senão, nulo.</summary>
    LastValid,
}

public enum StorageColumnType
{
    /// <summary>Segue o tipo da variável.</summary>
    Auto,
    Real,
    Integer,
    Boolean,
    Text,
}

public sealed record StorageTableColumn(Guid VariableId, string ColumnName, StorageColumnType Type = StorageColumnType.Auto);

/// <summary>
/// Modelo B: tabela personalizada em que cada variável é uma coluna e cada linha é um instante comum
/// (seção 17). Facilita consultas diretas em SQL, Excel, Power BI e Grafana sem PIVOT.
/// </summary>
public sealed class StorageTable
{
    public const int MaxColumns = 200;
    public const string TimestampColumn = "DateTimeUTC";
    public const string RecordIdColumn = "RecordId";
    public const string QualitySuffix = "_Quality";

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string TableName { get; set; } = string.Empty;

    /// <summary>Banco de destino. Nulo = histórico local (history.db).</summary>
    public Guid? DestinationId { get; set; }

    public int IntervalMs { get; set; } = 1_000;

    /// <summary>Variável de disparo: quando informada, a linha é gravada na borda do disparo em vez do intervalo.</summary>
    public Guid? TriggerVariableId { get; set; }

    public TriggerEdge TriggerEdge { get; set; } = TriggerEdge.Rising;

    public MissingValuePolicy MissingValuePolicy { get; set; } = MissingValuePolicy.Null;

    /// <summary>Idade máxima da última leitura para ela entrar na linha.</summary>
    public int MaxAgeMs { get; set; } = 10_000;

    /// <summary>Acrescenta uma coluna &lt;coluna&gt;_Quality por variável.</summary>
    public bool IncludeQualityColumns { get; set; }

    public List<StorageTableColumn> Columns { get; set; } = [];

    public bool Enabled { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return Error.Validation(nameof(Name), "Informe o nome da tabela personalizada.");
        }

        if (!SqlIdentifier.IsValid(TableName))
        {
            yield return Error.Validation(nameof(TableName), SqlIdentifier.Rule("O nome da tabela"));
        }

        if (IntervalMs is < VariableStorageSettings.MinIntervalMs or > 86_400_000)
        {
            yield return Error.Validation(nameof(IntervalMs), "O intervalo de gravação deve ficar entre 100 ms e 24 horas.");
        }

        if (MaxAgeMs is < 100 or > 86_400_000)
        {
            yield return Error.Validation(nameof(MaxAgeMs), "A idade máxima da leitura deve ficar entre 100 ms e 24 horas.");
        }

        if (Columns.Count == 0)
        {
            yield return Error.Validation(nameof(Columns), "Selecione pelo menos uma variável.");
        }

        if (Columns.Count > MaxColumns)
        {
            yield return Error.Validation(nameof(Columns), $"Uma tabela aceita no máximo {MaxColumns} variáveis.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TimestampColumn, RecordIdColumn };
        foreach (var column in Columns)
        {
            if (!SqlIdentifier.IsValid(column.ColumnName) || column.ColumnName.Length > SqlIdentifier.MaxLength - QualitySuffix.Length)
            {
                yield return Error.Validation(nameof(Columns), $"Coluna '{column.ColumnName}': {SqlIdentifier.Rule("o nome").ToLowerInvariant()} (até {SqlIdentifier.MaxLength - QualitySuffix.Length} caracteres).");
            }
            else if (!names.Add(column.ColumnName) || (IncludeQualityColumns && !names.Add(column.ColumnName + QualitySuffix)))
            {
                yield return Error.Validation(nameof(Columns), $"Coluna '{column.ColumnName}' repetida ou reservada.");
            }
        }

        if (Columns.Select(c => c.VariableId).Distinct().Count() != Columns.Count)
        {
            yield return Error.Validation(nameof(Columns), "Cada variável só pode aparecer uma vez na tabela.");
        }
    }
}

/// <summary>Alteração de estrutura aplicada num banco (histórico de alterações de schema, seção 17).</summary>
public sealed record SchemaChange(
    DateTimeOffset Timestamp,
    string Target,
    string TableName,
    string Statements,
    string? UserName);
