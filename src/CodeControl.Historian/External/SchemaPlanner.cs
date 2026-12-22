using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using CodeControl.Contracts;

namespace CodeControl.Historian.External;

/// <summary>
/// Compara a estrutura esperada com a existente e monta a prévia (seção 16): cria o que falta e acrescenta
/// colunas ausentes. Nunca altera tipo, nunca remove coluna e nunca apaga tabela: divergências viram aviso.
/// </summary>
public static class SchemaPlanner
{
    public static async Task<StructurePlan> PlanAsync(DbConnection connection, SqlDialect dialect, string? schema, string target, IReadOnlyList<TableSpec> specs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        ArgumentNullException.ThrowIfNull(specs);
        var existing = await dialect.ReadColumnsAsync(connection, schema, specs.Select(s => s.Name).ToList(), ct).ConfigureAwait(false);
        return Plan(dialect, schema, target, specs, existing);
    }

    public static StructurePlan Plan(SqlDialect dialect, string? schema, string target, IReadOnlyList<TableSpec> specs, IReadOnlyDictionary<string, Dictionary<string, string>> existing)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        ArgumentNullException.ThrowIfNull(specs);
        ArgumentNullException.ThrowIfNull(existing);
        var items = new List<StructureItem>();
        foreach (var spec in specs)
        {
            if (!existing.TryGetValue(spec.Name, out var columns) || columns.Count == 0)
            {
                items.Add(new StructureItem(spec.Name, spec.Description, StructureAction.Create, dialect.CreateTable(schema, spec),
                    [$"Tabela nova com {spec.Columns.Count} colunas."]));
                continue;
            }

            var add = new List<string>();
            var notes = new List<string>();
            var conflict = false;
            foreach (var column in spec.Columns)
            {
                if (!columns.TryGetValue(column.Name, out var type))
                {
                    add.Add(dialect.AddColumn(schema, spec.Name, column));
                    notes.Add($"Coluna '{column.Name}' será acrescentada ({dialect.TypeName(column.Kind)}, aceita nulo).");
                }
                else if (!dialect.IsCompatible(type, column.Kind))
                {
                    conflict = true;
                    notes.Add($"Coluna '{column.Name}' existe como '{type}', incompatível com {dialect.TypeName(column.Kind)}. Nada será alterado: ajuste a coluna manualmente ou use outra tabela.");
                }
            }

            var extra = columns.Keys.Where(c => spec.Columns.All(s => !string.Equals(s.Name, c, StringComparison.OrdinalIgnoreCase))).ToList();
            if (extra.Count > 0)
            {
                notes.Add($"Colunas que o DataHub não usa (mantidas como estão): {string.Join(", ", extra)}.");
            }

            var action = conflict ? StructureAction.Conflict : add.Count > 0 ? StructureAction.AddColumns : StructureAction.Ok;
            if (action == StructureAction.Ok)
            {
                notes.Insert(0, "Estrutura completa.");
            }

            items.Add(new StructureItem(spec.Name, spec.Description, action, conflict ? [] : add, notes));
        }

        return new StructurePlan(target, items, Fingerprint(items), null);
    }

    public static string Fingerprint(IEnumerable<StructureItem> items)
    {
        var text = string.Join('\n', items.SelectMany(i => i.Statements));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    /// <summary>Executa os comandos da prévia, um por vez, na ordem.</summary>
    public static async Task ApplyAsync(DbConnection connection, StructurePlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var statement in plan.Statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
