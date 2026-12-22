using CodeControl.Core.Storage;
using CodeControl.Core.Variables;

namespace CodeControl.Historian.External;

/// <summary>Tipo lógico de coluna; cada dialeto traduz para o tipo físico do banco.</summary>
public enum ColumnKind
{
    Uuid,
    Timestamp,
    Real,
    Integer,
    Boolean,

    /// <summary>Texto de até <see cref="HistoryColumns.MaxTextLength"/> caracteres.</summary>
    Text,

    /// <summary>Texto curto (qualidade, tipo de dado, unidade).</summary>
    ShortText,

    /// <summary>Chave inteira gerada pelo banco (só no histórico local).</summary>
    AutoKey,
}

public sealed record ColumnSpec(string Name, ColumnKind Kind, bool Nullable = true);

public sealed record IndexSpec(string Name, IReadOnlyList<string> Columns);

public sealed record TableSpec(string Name, string Description, IReadOnlyList<ColumnSpec> Columns, string PrimaryKey, IReadOnlyList<IndexSpec> Indexes);

/// <summary>Estruturas esperadas nos destinos: modelo A (normalizado) e modelo B (tabela por equipamento/grupo).</summary>
public static class TableSpecs
{
    public static TableSpec Variables(string name) => new(
        name,
        "Modelo A — cadastro das variáveis",
        [
            new("Id", ColumnKind.Uuid, false),
            new("DeviceId", ColumnKind.Uuid, false),
            new("DeviceName", ColumnKind.ShortText),
            new("Name", ColumnKind.ShortText, false),
            new("Description", ColumnKind.Text),
            new("DataType", ColumnKind.ShortText, false),
            new("Unit", ColumnKind.ShortText),
            new("UpdatedAtUTC", ColumnKind.Timestamp, false),
        ],
        "Id",
        []);

    public static TableSpec History(string name) => new(
        name,
        "Modelo A — histórico normalizado",
        [
            new("RecordId", ColumnKind.Uuid, false),
            new("VariableId", ColumnKind.Uuid, false),
            new("TimestampUTC", ColumnKind.Timestamp, false),
            new("NumericValue", ColumnKind.Real),
            new("IntegerValue", ColumnKind.Integer),
            new("BooleanValue", ColumnKind.Boolean),
            new("StringValue", ColumnKind.Text),
            new("Quality", ColumnKind.ShortText, false),
        ],
        "RecordId",
        [new($"IX_{name}_Variable_Time", ["VariableId", "TimestampUTC"])]);

    /// <summary>Modelo B. No banco externo a chave é o RecordId (UUID, idempotente); no local, um inteiro.</summary>
    public static TableSpec Custom(StorageTable table, IReadOnlyDictionary<Guid, Variable> variables, bool local)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(variables);
        var columns = new List<ColumnSpec>
        {
            new(StorageTable.RecordIdColumn, local ? ColumnKind.AutoKey : ColumnKind.Uuid, false),
            new(StorageTable.TimestampColumn, ColumnKind.Timestamp, false),
        };
        foreach (var column in table.Columns)
        {
            columns.Add(new(column.ColumnName, KindOf(column, variables.GetValueOrDefault(column.VariableId))));
            if (table.IncludeQualityColumns)
            {
                columns.Add(new(column.ColumnName + StorageTable.QualitySuffix, ColumnKind.ShortText));
            }
        }

        return new TableSpec(
            table.TableName,
            $"Modelo B — {table.Name}",
            columns,
            StorageTable.RecordIdColumn,
            [new($"IX_{table.TableName}_{StorageTable.TimestampColumn}", [StorageTable.TimestampColumn])]);
    }

    public static ColumnKind KindOf(StorageTableColumn column, Variable? variable)
    {
        ArgumentNullException.ThrowIfNull(column);
        return column.Type switch
        {
            StorageColumnType.Real => ColumnKind.Real,
            StorageColumnType.Integer => ColumnKind.Integer,
            StorageColumnType.Boolean => ColumnKind.Boolean,
            StorageColumnType.Text => ColumnKind.Text,
            _ => variable?.DataType switch
            {
                null => ColumnKind.Real,
                DataType.Boolean => ColumnKind.Boolean,
                DataType.String or DataType.DateTime => ColumnKind.Text,
                var t when t.Value.IsInteger() => ColumnKind.Integer,
                _ => ColumnKind.Real,
            },
        };
    }
}
