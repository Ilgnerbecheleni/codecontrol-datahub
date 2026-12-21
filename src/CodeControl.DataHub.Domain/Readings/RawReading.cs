using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Domain.Readings;

/// <summary>
/// Leitura como veio do conector: já decodificada no tipo da variável, mas ainda sem escala.
/// O DataHub normaliza (aplica escala) e gera a <see cref="Reading"/> final.
/// </summary>
public sealed record RawReading(
    VariableId VariableId,
    ReadingValue Value,
    Quality Quality,
    DateTimeOffset? SourceTimestamp = null)
{
    public static RawReading Failed(VariableId variable, Quality quality) => new(variable, ReadingValue.None, quality);
}
