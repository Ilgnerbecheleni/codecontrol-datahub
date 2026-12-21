namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>Seção "DataHub:Acquisition" do appsettings.</summary>
public sealed class AcquisitionOptions
{
    public const string SectionName = "DataHub:Acquisition";

    public TimeSpan ReconnectBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan ReconnectMaxDelay { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Tentativas seguidas antes de marcar o device como Faulted.</summary>
    public int MaxReconnectAttempts { get; set; } = 10;

    /// <summary>Espera após Faulted antes de recomeçar o ciclo de tentativas.</summary>
    public TimeSpan FaultedCooldown { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Intervalo de reconciliação com o cadastro, além dos avisos de mudança.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Fração aleatória (0–1) aplicada ao atraso para evitar reconexões sincronizadas.</summary>
    public double JitterRatio { get; set; } = 0.2;
}
