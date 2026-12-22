using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Common;

namespace CodeControl.Core.Storage;

/// <summary>Quando uma leitura vira registro de histórico (seção 18).</summary>
public enum StoragePolicy
{
    /// <summary>A cada intervalo de armazenamento.</summary>
    Periodic,

    /// <summary>Quando o valor (ou a qualidade) muda.</summary>
    OnChange,

    /// <summary>Quando varia pelo menos o deadband absoluto em relação ao último valor salvo.</summary>
    Deadband,

    /// <summary>Quando varia pelo menos um percentual do último valor salvo.</summary>
    Percent,

    /// <summary>Enquanto uma condição sobre o próprio valor for atendida (ex.: temperatura &gt; 800).</summary>
    Event,

    /// <summary>Quando uma variável de disparo (bit) muda de estado.</summary>
    Trigger,

    /// <summary>Por alteração (com deadband, se houver) e também após um intervalo máximo sem gravação.</summary>
    Hybrid,
}

public enum ConditionOperator
{
    GreaterThan,
    GreaterOrEqual,
    LessThan,
    LessOrEqual,
    Equal,
    NotEqual,
}

public enum TriggerEdge
{
    /// <summary>De falso para verdadeiro.</summary>
    Rising,

    /// <summary>De verdadeiro para falso.</summary>
    Falling,

    /// <summary>Qualquer mudança.</summary>
    Both,
}

/// <summary>
/// Parâmetros de armazenamento da variável que não cabem nas colunas já existentes
/// (<c>StoreHistory</c>, <c>StorageIntervalMs</c>, <c>Deadband</c> e <c>StorageTargets</c>). Guardado em JSON.
/// <para>
/// Uma condição de evento é só "operador + limite": o usuário nunca escreve código (regra 33 da especificação).
/// </para>
/// </summary>
public sealed record VariableStorageSettings
{
    public const int MinIntervalMs = 100;
    public const int MaxRetentionDays = 3650;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public StoragePolicy Policy { get; init; } = StoragePolicy.Periodic;

    /// <summary>Política percentual: variação mínima, em % do último valor salvo.</summary>
    public double PercentChange { get; init; } = 5;

    /// <summary>Política híbrida: grava mesmo sem mudança depois deste tempo.</summary>
    public int MaxIntervalMs { get; init; } = 60_000;

    public ConditionOperator EventOperator { get; init; } = ConditionOperator.GreaterThan;

    public double EventThreshold { get; init; }

    public Guid? TriggerVariableId { get; init; }

    public TriggerEdge TriggerEdge { get; init; } = TriggerEdge.Rising;

    /// <summary>Retenção própria em dias. Nulo = segue o limite global.</summary>
    public int? RetentionDays { get; init; }

    /// <summary>Quantidade máxima de registros desta variável no histórico local. Nulo = sem limite próprio.</summary>
    public long? MaxRecords { get; init; }

    public static VariableStorageSettings Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new VariableStorageSettings() : JsonSerializer.Deserialize<VariableStorageSettings>(json, Json) ?? new VariableStorageSettings();

    public string Write() => JsonSerializer.Serialize(this, Json);

    /// <summary>Valida em conjunto com as colunas da variável que também pertencem ao armazenamento.</summary>
    public IEnumerable<Error> Validate(int? intervalMs, double deadband, Guid variableId)
    {
        if (Policy is (StoragePolicy.Periodic or StoragePolicy.Event) && intervalMs is not null and < MinIntervalMs)
        {
            yield return Error.Validation("StorageIntervalMs", $"O intervalo de armazenamento deve ser de pelo menos {MinIntervalMs} ms.");
        }

        if (Policy == StoragePolicy.Periodic && intervalMs is null)
        {
            yield return Error.Validation("StorageIntervalMs", "Informe o intervalo de armazenamento da política periódica.");
        }

        if (Policy == StoragePolicy.Deadband && deadband <= 0)
        {
            yield return Error.Validation("Deadband", "Informe um deadband maior que zero para a política por deadband.");
        }

        if (Policy == StoragePolicy.Percent && (PercentChange <= 0 || PercentChange > 1000 || !double.IsFinite(PercentChange)))
        {
            yield return Error.Validation(nameof(PercentChange), "A variação percentual deve estar entre 0 e 1000 %.");
        }

        if (Policy == StoragePolicy.Hybrid && MaxIntervalMs < 1000)
        {
            yield return Error.Validation(nameof(MaxIntervalMs), "O intervalo máximo sem gravação deve ser de pelo menos 1 segundo.");
        }

        if (Policy == StoragePolicy.Event && !double.IsFinite(EventThreshold))
        {
            yield return Error.Validation(nameof(EventThreshold), "Informe o valor de comparação da condição.");
        }

        if (Policy == StoragePolicy.Trigger && TriggerVariableId is null)
        {
            yield return Error.Validation(nameof(TriggerVariableId), "Selecione a variável de disparo.");
        }

        if (Policy == StoragePolicy.Trigger && TriggerVariableId == variableId)
        {
            yield return Error.Validation(nameof(TriggerVariableId), "A variável de disparo deve ser outra variável.");
        }

        if (RetentionDays is < 1 or > MaxRetentionDays)
        {
            yield return Error.Validation(nameof(RetentionDays), $"A retenção deve ficar entre 1 e {MaxRetentionDays} dias.");
        }

        if (MaxRecords is < 100)
        {
            yield return Error.Validation(nameof(MaxRecords), "O limite de registros deve ser de pelo menos 100.");
        }
    }
}

/// <summary>
/// Destinos de gravação de uma variável, guardados na coluna <c>StorageTargets</c> como "local,&lt;id&gt;,&lt;id&gt;".
/// "Nenhum banco, somente monitoramento" é a variável com histórico desligado.
/// </summary>
public sealed record StorageTargetSet(bool Local, IReadOnlyList<Guid> External)
{
    public const string LocalToken = "local";

    public static StorageTargetSet Default { get; } = new(true, []);

    public bool IsEmpty => !Local && External.Count == 0;

    /// <summary>Vazio ou nulo = só o banco interno (padrão das versões anteriores).</summary>
    public static StorageTargetSet Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Default;
        }

        var local = false;
        var external = new List<Guid>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, LocalToken, StringComparison.OrdinalIgnoreCase))
            {
                local = true;
            }
            else if (Guid.TryParse(part, out var id) && !external.Contains(id))
            {
                external.Add(id);
            }
        }

        return new StorageTargetSet(local, external);
    }

    public string Format() => string.Join(',', (Local ? [LocalToken] : Array.Empty<string>()).Concat(External.Select(e => e.ToString())));
}
