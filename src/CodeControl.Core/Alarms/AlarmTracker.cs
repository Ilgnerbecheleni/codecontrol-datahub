namespace CodeControl.Core.Alarms;

/// <summary>Mudança de estado produzida pelo <see cref="AlarmTracker"/>; vira evento no histórico de alarmes.</summary>
public sealed record AlarmTransition(AlarmEventType Type, DateTimeOffset At, double? Value, TimeSpan? Duration, string? User = null, string? Comment = null);

/// <summary>
/// Condição de cada tipo de alarme, com histerese. A histerese só vale para sair do alarme: um alto ativa acima do
/// limite e só normaliza abaixo de (limite − histerese). Sem isso, um valor oscilando em cima do limite liga e
/// desliga o alarme sem parar (e enche a caixa de e-mail).
/// </summary>
public static class AlarmCondition
{
    /// <summary>Condição sobre um valor numérico. Nulo = sem leitura confiável: o alarme mantém o estado atual.</summary>
    public static bool? ForValue(AlarmDefinition definition, double? value, bool currentlyActive)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (value is not { } v || !double.IsFinite(v))
        {
            return null;
        }

        var limit = definition.Limit ?? double.NaN;
        var h = Math.Max(0, definition.Hysteresis);
        return definition.Kind switch
        {
            AlarmKind.HighHigh or AlarmKind.High => double.IsNaN(limit) ? null : currentlyActive ? v >= limit - h : v > limit,
            AlarmKind.Low or AlarmKind.LowLow => double.IsNaN(limit) ? null : currentlyActive ? v <= limit + h : v < limit,
            AlarmKind.DigitalState => (v != 0) == definition.DigitalState,

            // Disco: valor = MB livres; buffer: valor = % ocupado.
            AlarmKind.LowDiskSpace => double.IsNaN(limit) ? null : currentlyActive ? v <= limit + h : v < limit,
            AlarmKind.BufferNearLimit => double.IsNaN(limit) ? null : currentlyActive ? v >= limit - h : v >= limit,

            // Sem atualização: valor = segundos desde a última leitura boa.
            AlarmKind.Stale => double.IsNaN(limit) ? null : v > limit,
            _ => null,
        };
    }
}

/// <summary>
/// Máquina de estados de um alarme: atrasos de ativação/normalização, reconhecimento e retorno ao normal sem
/// reconhecimento. Sem relógio próprio nem E/S: o motor passa o horário, e os testes cobrem todas as regras.
/// </summary>
public sealed class AlarmTracker(AlarmDefinition definition)
{
    private DateTimeOffset? _pendingSince;

    public AlarmDefinition Definition { get; private set; } = definition;

    /// <summary>Condição de alarme confirmada (depois do atraso).</summary>
    public bool IsActive { get; private set; }

    /// <summary>Estado na lista de alarmes; nulo = fora da lista.</summary>
    public AlarmState? State { get; private set; }

    public DateTimeOffset? ActivatedAt { get; private set; }

    public DateTimeOffset? NormalizedAt { get; private set; }

    public DateTimeOffset? AcknowledgedAt { get; private set; }

    public string? AcknowledgedBy { get; private set; }

    public double? ValueAtActivation { get; private set; }

    public double? LastValue { get; private set; }

    /// <summary>Última notificação enviada para a fila (anti-repetição).</summary>
    public DateTimeOffset? LastNotificationAt { get; set; }

    /// <summary>Troca o cadastro mantendo o estado (edição de limite/prioridade não zera um alarme ativo).</summary>
    public void Redefine(AlarmDefinition updated) => Definition = updated;

    /// <summary>Restaura um alarme que estava na lista quando o motor parou (alarmes ativos nunca se perdem).</summary>
    public void Restore(AlarmState state, DateTimeOffset activatedAt, double? value, DateTimeOffset? normalizedAt, DateTimeOffset? acknowledgedAt, string? acknowledgedBy)
    {
        State = state;
        IsActive = state != AlarmState.NormalUnacknowledged;
        ActivatedAt = activatedAt;
        ValueAtActivation = value;
        LastValue = value;
        NormalizedAt = normalizedAt;
        AcknowledgedAt = acknowledgedAt;
        AcknowledgedBy = acknowledgedBy;
    }

    /// <summary>
    /// Avalia a condição atual. <paramref name="condition"/> nulo (sem leitura boa) cancela uma ativação ou
    /// normalização pendente e mantém o estado: nada é inventado.
    /// </summary>
    public AlarmTransition? Update(bool? condition, double? value, DateTimeOffset now)
    {
        if (value is not null)
        {
            LastValue = value;
        }

        if (condition is not { } desired)
        {
            _pendingSince = null;
            return null;
        }

        if (desired == IsActive)
        {
            _pendingSince = null;
            return null;
        }

        _pendingSince ??= now;
        var delay = TimeSpan.FromSeconds(desired ? Definition.ActivationDelaySeconds : Definition.NormalizationDelaySeconds);
        if (now - _pendingSince.Value < delay)
        {
            return null;
        }

        _pendingSince = null;
        return desired ? Activate(value, now) : Normalize(value, now);
    }

    public AlarmTransition? Acknowledge(string user, string? comment, DateTimeOffset now)
    {
        switch (State)
        {
            case AlarmState.ActiveUnacknowledged:
                State = AlarmState.ActiveAcknowledged;
                break;
            case AlarmState.NormalUnacknowledged:
                State = null;
                break;
            default:
                return null;
        }

        AcknowledgedAt = now;
        AcknowledgedBy = user;
        return new AlarmTransition(AlarmEventType.Acknowledged, now, LastValue, ActivatedAt is { } at ? now - at : null, user, comment);
    }

    private AlarmTransition Activate(double? value, DateTimeOffset now)
    {
        IsActive = true;
        State = AlarmState.ActiveUnacknowledged;
        ActivatedAt = now;
        NormalizedAt = null;
        AcknowledgedAt = null;
        AcknowledgedBy = null;
        ValueAtActivation = value;
        return new AlarmTransition(AlarmEventType.Activated, now, value, null);
    }

    private AlarmTransition Normalize(double? value, DateTimeOffset now)
    {
        IsActive = false;
        NormalizedAt = now;
        var duration = ActivatedAt is { } at ? now - at : (TimeSpan?)null;
        State = State == AlarmState.ActiveUnacknowledged && Definition.RequiresAcknowledgement ? AlarmState.NormalUnacknowledged : null;
        return new AlarmTransition(AlarmEventType.Normalized, now, value, duration);
    }
}
