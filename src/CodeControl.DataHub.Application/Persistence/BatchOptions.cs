namespace CodeControl.DataHub.Application.Persistence;

/// <summary>Seção "DataHub:Persistence:Batch" do appsettings.</summary>
public sealed class BatchOptions
{
    public const string SectionName = "DataHub:Persistence:Batch";

    /// <summary>Grava quando o buffer atinge este tamanho...</summary>
    public int MaxSize { get; set; } = 500;

    /// <summary>...ou quando a leitura mais antiga do buffer tem esta idade.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Limite de leituras retidas enquanto o banco está fora. Acima disso, descarta as mais antigas.</summary>
    public int MaxPending { get; set; } = 50_000;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);
}
