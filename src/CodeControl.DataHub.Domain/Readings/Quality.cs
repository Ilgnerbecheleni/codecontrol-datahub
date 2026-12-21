namespace CodeControl.DataHub.Domain.Readings;

public enum Quality
{
    Good,
    Bad,
    Timeout,

    /// <summary>Valor antigo demais em relação ao intervalo de leitura.</summary>
    Stale,
}
