using CodeControl.Core.Values;

namespace CodeControl.Core.Storage;

/// <summary>Memória da última gravação de uma variável, usada para decidir a próxima.</summary>
public sealed class StorageDecisionState
{
    public bool HasStored { get; private set; }

    public VariableValue LastValue { get; private set; }

    public DataQuality LastQuality { get; private set; }

    public DateTimeOffset LastStoredAt { get; private set; }

    /// <summary>Política por evento: a condição estava atendida na última leitura.</summary>
    public bool ConditionWasMet { get; set; }

    public void Remember(VariableValue value, DataQuality quality, DateTimeOffset at)
    {
        HasStored = true;
        LastValue = value;
        LastQuality = quality;
        LastStoredAt = at;
    }
}

/// <summary>
/// Decide se uma leitura vira registro (seção 18). Função pura sobre o estado: fácil de testar, sem banco e sem relógio.
/// <para>Regras comuns a todas as políticas:</para>
/// <list type="bullet">
/// <item>A primeira leitura com valor sempre é gravada (o histórico precisa de um ponto inicial).</item>
/// <item>Mudança de qualidade sempre é gravada: o histórico mostra quando o dado ficou ruim e quando voltou,
/// em vez de "esticar" o último valor bom.</item>
/// <item>A política por disparo não grava pela própria leitura: quem decide é a variável de disparo.</item>
/// </list>
/// </summary>
public static class StoragePolicyEvaluator
{
    /// <param name="intervalMs">Intervalo de armazenamento da variável (periódica e evento).</param>
    /// <param name="deadband">Deadband absoluto (políticas deadband e híbrida).</param>
    public static bool ShouldStore(
        VariableStorageSettings settings,
        int? intervalMs,
        double deadband,
        StorageDecisionState state,
        VariableValue value,
        DataQuality quality,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(state);
        if (quality is DataQuality.Waiting or DataQuality.Disabled)
        {
            return false;
        }

        if (settings.Policy == StoragePolicy.Trigger)
        {
            return false;
        }

        if (settings.Policy == StoragePolicy.Event)
        {
            return EvaluateEvent(settings, intervalMs, state, value, quality, at);
        }

        if (!state.HasStored)
        {
            return true;
        }

        if (quality != state.LastQuality)
        {
            return true;
        }

        // Tolerância de 5% (até 50 ms): leituras chegam com alguns ms de variação; sem ela, uma amostra que chega
        // 2 ms antes do intervalo é pulada e o período real vira 1,5× o configurado (achado no teste de carga).
        var elapsedMs = (at - state.LastStoredAt).TotalMilliseconds;
        var periodMs = intervalMs ?? 1000;
        return settings.Policy switch
        {
            StoragePolicy.Periodic => elapsedMs >= periodMs - Math.Min(periodMs * 0.05, 50),
            StoragePolicy.OnChange => !SameValue(value, state.LastValue),
            StoragePolicy.Deadband => ExceedsDeadband(value, state.LastValue, deadband),
            StoragePolicy.Percent => ExceedsPercent(value, state.LastValue, settings.PercentChange),
            StoragePolicy.Hybrid => elapsedMs >= settings.MaxIntervalMs || (deadband > 0 ? ExceedsDeadband(value, state.LastValue, deadband) : !SameValue(value, state.LastValue)),
            _ => false,
        };
    }

    /// <summary>Política por disparo: a variável de disparo passou pela borda configurada?</summary>
    public static bool IsTriggered(TriggerEdge edge, bool? previous, bool current) =>
        previous is { } before && before != current && edge switch
        {
            TriggerEdge.Rising => current,
            TriggerEdge.Falling => !current,
            _ => true,
        };

    /// <summary>Lê um valor como estado de disparo: booleano, ou número diferente de zero.</summary>
    public static bool? AsTriggerState(VariableValue value) => value.Kind switch
    {
        ValueKind.Boolean => value.Boolean,
        ValueKind.Number when double.IsFinite(value.Number) => value.Number != 0,
        _ => null,
    };

    public static bool ConditionMet(ConditionOperator op, double threshold, VariableValue value)
    {
        if (value.AsDouble() is not { } number || !double.IsFinite(number))
        {
            return false;
        }

        return op switch
        {
            ConditionOperator.GreaterThan => number > threshold,
            ConditionOperator.GreaterOrEqual => number >= threshold,
            ConditionOperator.LessThan => number < threshold,
            ConditionOperator.LessOrEqual => number <= threshold,
            ConditionOperator.Equal => number.Equals(threshold),
            _ => !number.Equals(threshold),
        };
    }

    /// <summary>
    /// Evento: grava enquanto a condição está atendida (no máximo uma vez por intervalo; sem intervalo, toda leitura)
    /// e grava também a primeira leitura depois que ela deixa de ser atendida, para marcar o fim do evento.
    /// </summary>
    private static bool EvaluateEvent(VariableStorageSettings settings, int? intervalMs, StorageDecisionState state, VariableValue value, DataQuality quality, DateTimeOffset at)
    {
        var met = quality == DataQuality.Good && ConditionMet(settings.EventOperator, settings.EventThreshold, value);
        var wasMet = state.ConditionWasMet;
        state.ConditionWasMet = met;
        if (!met)
        {
            return wasMet;
        }

        if (!wasMet || !state.HasStored)
        {
            return true;
        }

        return (at - state.LastStoredAt).TotalMilliseconds >= (intervalMs ?? 0);
    }

    private static bool SameValue(VariableValue a, VariableValue b) =>
        a.Kind == b.Kind && a.Kind switch
        {
            ValueKind.Number => a.Number.Equals(b.Number),
            ValueKind.Boolean => a.Boolean == b.Boolean,
            ValueKind.Text => string.Equals(a.Text, b.Text, StringComparison.Ordinal),
            ValueKind.DateTime => a.DateTime == b.DateTime,
            _ => true,
        };

    private static bool ExceedsDeadband(VariableValue value, VariableValue last, double deadband)
    {
        if (value.Kind != ValueKind.Number || last.Kind != ValueKind.Number)
        {
            return !SameValue(value, last);
        }

        if (!double.IsFinite(value.Number) || !double.IsFinite(last.Number))
        {
            return !SameValue(value, last);
        }

        return Math.Abs(value.Number - last.Number) >= deadband;
    }

    /// <summary>Percentual sobre o último valor salvo. Com último valor zero, qualquer mudança conta.</summary>
    private static bool ExceedsPercent(VariableValue value, VariableValue last, double percent)
    {
        if (value.Kind != ValueKind.Number || last.Kind != ValueKind.Number || !double.IsFinite(value.Number) || !double.IsFinite(last.Number))
        {
            return !SameValue(value, last);
        }

        if (last.Number == 0)
        {
            return value.Number != 0;
        }

        return Math.Abs(value.Number - last.Number) >= Math.Abs(last.Number) * percent / 100.0;
    }
}
