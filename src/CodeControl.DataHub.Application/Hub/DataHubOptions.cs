namespace CodeControl.DataHub.Application.Hub;

/// <summary>Seção "DataHub:Hub" do appsettings.</summary>
public sealed class DataHubOptions
{
    public const string SectionName = "DataHub:Hub";

    /// <summary>Um valor fica Stale depois de StaleFactor × intervalo de leitura do device.</summary>
    public double StaleFactor { get; set; } = 3;

    /// <summary>Capacidade da fila de cada consumidor do barramento.</summary>
    public int SubscriberCapacity { get; set; } = 100_000;
}
