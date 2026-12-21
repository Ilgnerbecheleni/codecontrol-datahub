namespace CodeControl.Core.Values;

/// <summary>Qualidade do dado, no padrão usual de sistemas SCADA.</summary>
public enum DataQuality
{
    /// <summary>Aguardando a primeira leitura.</summary>
    Waiting,
    Good,
    Bad,
    Uncertain,

    /// <summary>Sem atualização dentro do tempo limite.</summary>
    Stale,
    Disconnected,
    Disabled,
}
