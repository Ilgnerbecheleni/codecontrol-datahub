namespace CodeControl.Core.Calculations;

/// <summary>Variável que uma expressão pode referenciar: [Nome] (se for único) ou [Dispositivo/Nome].</summary>
public sealed record ReferenceCandidate(Guid VariableId, string DeviceName, string VariableName, string? Expression = null)
{
    public string FullName => $"{DeviceName}/{VariableName}";

    public bool IsCalculated => Expression is not null;
}

/// <summary>
/// Resolve nomes de variáveis e detecta dependências circulares entre variáveis calculadas (seção 27).
/// </summary>
public sealed class CalculatedReferences
{
    private readonly IReadOnlyList<ReferenceCandidate> _candidates;
    private readonly Dictionary<string, ReferenceCandidate> _byFullName;
    private readonly ILookup<string, ReferenceCandidate> _byName;

    public CalculatedReferences(IEnumerable<ReferenceCandidate> candidates)
    {
        _candidates = candidates.ToList();
        _byFullName = new Dictionary<string, ReferenceCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _candidates)
        {
            _byFullName.TryAdd(c.FullName.Trim(), c);
        }

        _byName = _candidates.ToLookup(c => c.VariableName.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ReferenceCandidate> Candidates => _candidates;

    /// <summary>Variável referenciada ou mensagem de erro (inexistente ou nome repetido em dois dispositivos).</summary>
    public (ReferenceCandidate? Variable, string? Error) Resolve(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var name = reference.Trim();
        if (_byFullName.TryGetValue(name, out var exact))
        {
            return (exact, null);
        }

        var matches = _byName[name].ToList();
        return matches.Count switch
        {
            1 => (matches[0], null),
            0 => (null, $"A variável [{name}] não existe. Use [Nome] ou [Dispositivo/Nome]."),
            _ => (null, $"[{name}] existe em mais de um dispositivo ({string.Join(", ", matches.Select(m => m.DeviceName))}). Use [Dispositivo/{name}]."),
        };
    }

    /// <summary>
    /// Confere a expressão de <paramref name="variableId"/> (nova ou alterada) junto com as demais calculadas:
    /// referências existentes, nenhuma a si mesma e nenhum ciclo (A usa B, B usa A).
    /// </summary>
    public IReadOnlyList<string> Validate(Guid variableId, CalculatedExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var errors = new List<string>();
        var direct = new List<Guid>();
        foreach (var reference in expression.References)
        {
            var (variable, error) = Resolve(reference);
            if (variable is null)
            {
                errors.Add(error!);
            }
            else if (variable.VariableId == variableId)
            {
                errors.Add($"A expressão não pode usar a própria variável [{reference}].");
            }
            else
            {
                direct.Add(variable.VariableId);
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        // Grafo de dependências entre calculadas, com a expressão nova no lugar da antiga.
        var graph = new Dictionary<Guid, List<Guid>> { [variableId] = direct };
        foreach (var c in _candidates.Where(c => c.IsCalculated && c.VariableId != variableId))
        {
            graph[c.VariableId] = CalculatedExpression.TryParse(c.Expression, out var parsed, out _)
                ? parsed!.References.Select(r => Resolve(r).Variable?.VariableId).OfType<Guid>().ToList()
                : [];
        }

        if (FindCycle(graph, variableId) is { } cycle)
        {
            var names = cycle.Select(id => _candidates.FirstOrDefault(c => c.VariableId == id)?.VariableName ?? "esta variável");
            errors.Add($"Referência circular: {string.Join(" → ", names)}.");
        }

        return errors;
    }

    /// <summary>Ordem de cálculo: dependências antes de quem as usa (as fora do ciclo; ciclos ficam no fim).</summary>
    public static IReadOnlyList<Guid> Order(IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        var result = new List<Guid>();
        var state = new Dictionary<Guid, int>();

        void Visit(Guid id)
        {
            if (state.GetValueOrDefault(id) != 0)
            {
                return;
            }

            state[id] = 1;
            foreach (var dep in dependencies.GetValueOrDefault(id) ?? [])
            {
                if (dependencies.ContainsKey(dep))
                {
                    Visit(dep);
                }
            }

            state[id] = 2;
            result.Add(id);
        }

        foreach (var id in dependencies.Keys)
        {
            Visit(id);
        }

        return result;
    }

    private static List<Guid>? FindCycle(Dictionary<Guid, List<Guid>> graph, Guid start)
    {
        var path = new List<Guid>();
        var visiting = new HashSet<Guid>();
        var done = new HashSet<Guid>();

        List<Guid>? Dfs(Guid node)
        {
            if (visiting.Contains(node))
            {
                var from = path.IndexOf(node);
                return [.. path.Skip(from), node];
            }

            if (!done.Add(node))
            {
                return null;
            }

            visiting.Add(node);
            path.Add(node);
            foreach (var next in graph.GetValueOrDefault(node) ?? [])
            {
                if (graph.ContainsKey(next) && Dfs(next) is { } cycle)
                {
                    return cycle;
                }
            }

            path.RemoveAt(path.Count - 1);
            visiting.Remove(node);
            return null;
        }

        return Dfs(start);
    }
}
