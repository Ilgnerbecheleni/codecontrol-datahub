using System.Data;
using System.Data.Common;
using System.Text.Json;

namespace CodeControl.Historian.External;

/// <summary>Grava lotes com um comando preparado por lote, dentro da transação do chamador.</summary>
public static class TableWriter
{
    /// <summary>Linhas do modelo B. No local (chave automática) a coluna RecordId não entra no INSERT.</summary>
    public static async Task<int> WriteRowsAsync(
        DbConnection connection, DbTransaction transaction, SqlDialect dialect, string? schema, TableSpec spec,
        IReadOnlyList<(Guid RecordId, DateTimeOffset Timestamp, Func<string, object?> Value)> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(dialect);
        if (rows.Count == 0)
        {
            return 0;
        }

        var local = spec.Columns.Any(c => c.Kind == ColumnKind.AutoKey);
        var columns = spec.Columns.Where(c => c.Kind != ColumnKind.AutoKey).ToList();
        var sql = local
            ? $"INSERT INTO {dialect.Qualify(schema, spec.Name)} ({string.Join(", ", columns.Select(c => dialect.Quote(c.Name)))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"@p{i}"))})"
            : dialect.InsertIdempotent(schema, spec.Name, columns.Select(c => c.Name).ToList(), spec.PrimaryKey);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var parameters = columns.Select((_, i) => AddParameter(command, $"@p{i}")).ToArray();
        var written = 0;
        foreach (var (recordId, timestamp, value) in rows)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                var column = columns[i];
                object? raw = column.Name switch
                {
                    Core.Storage.StorageTable.RecordIdColumn => recordId,
                    Core.Storage.StorageTable.TimestampColumn => timestamp,
                    _ => value(column.Name),
                };
                parameters[i].Value = dialect.ToParameter(column.Kind, raw);
            }

            written += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0 ? 1 : 0;
        }

        return written;
    }

    /// <summary>Histórico do modelo A, idempotente pelo RecordId.</summary>
    public static async Task<int> WriteHistoryAsync(
        DbConnection connection, DbTransaction transaction, SqlDialect dialect, string? schema, TableSpec spec,
        IReadOnlyList<(Guid RecordId, HistoryPayload Payload)> records, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(dialect);
        if (records.Count == 0)
        {
            return 0;
        }

        var columns = spec.Columns.Select(c => c.Name).ToList();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = dialect.InsertIdempotent(schema, spec.Name, columns, spec.PrimaryKey);
        var parameters = columns.Select((_, i) => AddParameter(command, $"@p{i}")).ToArray();
        var written = 0;
        foreach (var (recordId, p) in records)
        {
            object?[] values = [recordId, p.VariableId, p.Timestamp, p.Numeric, p.Integer, p.Boolean, p.Text, p.Quality];
            for (var i = 0; i < values.Length; i++)
            {
                parameters[i].Value = dialect.ToParameter(spec.Columns[i].Kind, values[i]);
            }

            written += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0 ? 1 : 0;
        }

        return written;
    }

    public static async Task UpsertVariablesAsync(
        DbConnection connection, DbTransaction transaction, SqlDialect dialect, string? schema, TableSpec spec,
        IReadOnlyList<Local.VariableMeta> variables, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentNullException.ThrowIfNull(dialect);
        if (variables.Count == 0)
        {
            return;
        }

        var columns = spec.Columns.Select(c => c.Name).ToList();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = dialect.Upsert(schema, spec.Name, columns, spec.PrimaryKey);
        var parameters = columns.Select((_, i) => AddParameter(command, $"@p{i}")).ToArray();
        foreach (var v in variables)
        {
            object?[] values = [v.Id, v.DeviceId, v.DeviceName, v.Name, v.Description, v.DataType.ToString(), v.Unit, now];
            for (var i = 0; i < values.Length; i++)
            {
                parameters[i].Value = dialect.ToParameter(spec.Columns[i].Kind, values[i]);
            }

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Converte o valor JSON guardado no buffer para o tipo da coluna.</summary>
    public static object? FromJson(JsonElement element, ColumnKind kind) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True or JsonValueKind.False when kind == ColumnKind.Boolean => element.GetBoolean(),
        JsonValueKind.True or JsonValueKind.False => kind is ColumnKind.Integer or ColumnKind.Real ? (element.GetBoolean() ? 1 : 0) : element.GetBoolean().ToString(),
        JsonValueKind.Number when kind == ColumnKind.Integer => element.TryGetInt64(out var l) ? l : (long)Math.Round(element.GetDouble()),
        JsonValueKind.Number when kind == ColumnKind.Boolean => element.GetDouble() != 0,
        JsonValueKind.Number when kind is ColumnKind.Text or ColumnKind.ShortText => element.GetRawText(),
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.String when kind == ColumnKind.Real && element.GetString() is { } s => s is "NaN" or "Infinity" or "-Infinity" ? null : double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null,
        _ => element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText(),
    };

    private static DbParameter AddParameter(DbCommand command, string name)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Direction = ParameterDirection.Input;
        command.Parameters.Add(parameter);
        return parameter;
    }
}
