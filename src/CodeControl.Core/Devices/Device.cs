namespace CodeControl.Core.Devices;

/// <summary>
/// Equipamento monitorado. Pertence ao projeto e agrupa variáveis.
/// O Id é estável (GUID v7): renomear não quebra referências de histórico, alarmes ou dashboards.
/// </summary>
public sealed class Device
{
    public const int MaxNameLength = 100;
    public const int MaxTextLength = 200;
    public const int MaxDescriptionLength = 1000;
    public const int MinPollingIntervalMs = 100;
    public const int MaxPollingIntervalMs = 3_600_000;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public string? Manufacturer { get; set; }

    public string? Model { get; set; }

    public string? Location { get; set; }

    /// <summary>Área, setor ou pasta usada para agrupar na árvore.</summary>
    public string? Group { get; set; }

    public ProtocolType Protocol { get; set; } = ProtocolType.Simulator;

    /// <summary>Configuração de comunicação específica do protocolo, em JSON (cada driver define o seu formato).</summary>
    public string? ConnectionSettingsJson { get; set; }

    public int PollingIntervalMs { get; set; } = 1000;

    public int TimeoutMs { get; set; } = 3000;

    public int RetryCount { get; set; } = 3;

    public int ReconnectIntervalMs { get; set; } = 5000;

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Cópia rasa com novo Id, usada em "Duplicar".</summary>
    public Device CloneAsNew(string newName) => new()
    {
        Name = newName,
        Description = Description,
        Manufacturer = Manufacturer,
        Model = Model,
        Location = Location,
        Group = Group,
        Protocol = Protocol,
        ConnectionSettingsJson = ConnectionSettingsJson,
        PollingIntervalMs = PollingIntervalMs,
        TimeoutMs = TimeoutMs,
        RetryCount = RetryCount,
        ReconnectIntervalMs = ReconnectIntervalMs,
        Enabled = Enabled,
    };
}
