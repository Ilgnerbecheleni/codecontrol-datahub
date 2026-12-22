using CodeControl.Core.Devices;
using CodeControl.Core.Storage;
using CodeControl.Core.Variables;
using CodeControl.Historian.External;
using CodeControl.Historian.Local;

namespace CodeControl.Historian.Recording;

/// <summary>Variável com histórico ligado, com a política já interpretada.</summary>
public sealed class VariablePlan(Variable variable, VariableStorageSettings settings, StorageTargetSet targets, StorageDecisionState state)
{
    public Variable Variable { get; } = variable;

    public VariableStorageSettings Settings { get; } = settings;

    public StorageTargetSet Targets { get; } = targets;

    public StorageDecisionState State { get; } = state;
}

/// <summary>Tabela personalizada ativa. O estado (próxima linha, contadores) sobrevive a recargas do cadastro.</summary>
public sealed class TablePlan(StorageTable table, TableSpec spec, Dictionary<string, (Guid VariableId, ColumnKind Kind)> columns, TableRuntime runtime)
{
    public StorageTable Table { get; } = table;

    public TableSpec Spec { get; } = spec;

    /// <summary>Coluna de valor → variável e tipo.</summary>
    public Dictionary<string, (Guid VariableId, ColumnKind Kind)> Columns { get; } = columns;

    public TableRuntime Runtime { get; } = runtime;

    public string? DestinationKey => Table.DestinationId is { } id ? StorageDestinations.Key(id) : null;
}

public sealed class TableRuntime
{
    public DateTimeOffset NextDue { get; set; }

    public long Rows { get; set; }

    public DateTimeOffset? LastRow { get; set; }

    public string? LastError { get; set; }
}

public static class StorageDestinations
{
    public const string HistoryTarget = "history";

    public static string Key(Guid databaseId) => $"db:{databaseId:D}";

    public static string TableTarget(Guid tableId) => $"table:{tableId:D}";
}

/// <summary>O que o gravador precisa saber do cadastro, montado a cada recarga.</summary>
public sealed class RecorderPlan
{
    public static readonly RecorderPlan Empty = new();

    public Dictionary<Guid, VariablePlan> Variables { get; } = [];

    /// <summary>Variável de disparo → variáveis com política "por disparo".</summary>
    public Dictionary<Guid, List<VariablePlan>> TriggerDependents { get; } = [];

    /// <summary>Variável de disparo → tabelas disparadas por ela.</summary>
    public Dictionary<Guid, List<TablePlan>> TriggerTables { get; } = [];

    public List<TablePlan> IntervalTables { get; } = [];

    public List<TablePlan> AllTables { get; } = [];

    /// <summary>Variáveis cujas amostras o gravador precisa receber.</summary>
    public HashSet<Guid> Watched { get; } = [];

    public Dictionary<Guid, VariableMeta> Meta { get; } = [];

    public Dictionary<Guid, ExternalDatabase> Destinations { get; } = [];

    public DataType TypeOf(Guid variableId) => Meta.TryGetValue(variableId, out var meta) ? meta.DataType : DataType.Float64;

    public static RecorderPlan Build(
        IReadOnlyList<Device> devices,
        IReadOnlyList<Variable> variables,
        IReadOnlyList<StorageTable> tables,
        IReadOnlyList<ExternalDatabase> databases,
        RecorderPlan previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var plan = new RecorderPlan();
        var devicesById = devices.ToDictionary(d => d.Id);
        var variablesById = variables.ToDictionary(v => v.Id);
        foreach (var database in databases.Where(d => d.Enabled))
        {
            plan.Destinations[database.Id] = database;
        }

        foreach (var variable in variables)
        {
            var deviceName = devicesById.TryGetValue(variable.DeviceId, out var device) ? device.Name : "?";
            plan.Meta[variable.Id] = new VariableMeta(variable.Id, variable.DeviceId, deviceName, variable.Name, variable.Description, variable.DataType, variable.Unit);
        }

        foreach (var variable in variables.Where(v => v.StoreHistory && devicesById.ContainsKey(v.DeviceId)))
        {
            VariableStorageSettings settings;
            try
            {
                settings = VariableStorageSettings.Read(variable.StorageSettingsJson);
            }
            catch (System.Text.Json.JsonException)
            {
                continue; // cadastro corrompido: o validador já impede salvar assim; não grava em vez de adivinhar
            }

            var state = previous.Variables.TryGetValue(variable.Id, out var old) ? old.State : new StorageDecisionState();
            var vp = new VariablePlan(variable, settings, StorageTargetSet.Parse(variable.StorageTargets), state);
            plan.Variables[variable.Id] = vp;
            plan.Watched.Add(variable.Id);
            if (settings.Policy == StoragePolicy.Trigger && settings.TriggerVariableId is { } trigger)
            {
                Add(plan.TriggerDependents, trigger, vp);
                plan.Watched.Add(trigger);
            }
        }

        var previousTables = previous.AllTables.ToDictionary(t => t.Table.Id);
        foreach (var table in tables.Where(t => t.Enabled))
        {
            if (table.DestinationId is { } destination && !plan.Destinations.ContainsKey(destination))
            {
                continue; // banco desabilitado ou excluído: a tabela fica parada (o status mostra)
            }

            var local = table.DestinationId is null;
            var spec = TableSpecs.Custom(table, variablesById, local);
            var columns = table.Columns
                .Where(c => variablesById.ContainsKey(c.VariableId))
                .ToDictionary(c => c.ColumnName, c => (c.VariableId, TableSpecs.KindOf(c, variablesById[c.VariableId])), StringComparer.OrdinalIgnoreCase);
            var runtime = previousTables.TryGetValue(table.Id, out var old) && old.Table.IntervalMs == table.IntervalMs ? old.Runtime : new TableRuntime();
            var tp = new TablePlan(table, spec, columns, runtime);
            plan.AllTables.Add(tp);
            foreach (var column in columns.Values)
            {
                plan.Watched.Add(column.VariableId);
            }

            if (table.TriggerVariableId is { } trigger)
            {
                Add(plan.TriggerTables, trigger, tp);
                plan.Watched.Add(trigger);
            }
            else
            {
                plan.IntervalTables.Add(tp);
            }
        }

        return plan;
    }

    private static void Add<T>(Dictionary<Guid, List<T>> map, Guid key, T value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(value);
    }
}
