namespace CodeControl.DataHub.Application.Persistence;

/// <summary>Seção "DataHub:Persistence:Retention" do appsettings.</summary>
public sealed class RetentionOptions
{
    public const string SectionName = "DataHub:Persistence:Retention";

    public bool Enabled { get; set; } = true;

    /// <summary>Leituras recebidas há mais de N dias são apagadas.</summary>
    public int Days { get; set; } = 30;

    public TimeSpan RunEvery { get; set; } = TimeSpan.FromHours(1);
}
