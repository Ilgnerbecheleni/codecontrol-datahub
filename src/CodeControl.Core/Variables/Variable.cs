using CodeControl.Core.Simulation;

namespace CodeControl.Core.Variables;

/// <summary>
/// Variável (tag) de um dispositivo. O Id interno é estável: renomear não perde o histórico.
/// Toda variável nasce somente leitura (<see cref="AllowWrite"/> = false).
/// </summary>
public sealed class Variable
{
    public const int MaxNameLength = 100;
    public const int MaxAddressLength = 1024;
    public const int MaxUnitLength = 20;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid DeviceId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public string? Group { get; set; }

    public DataType DataType { get; set; } = DataType.Float32;

    /// <summary>Endereço (Modbus), tópico (MQTT) ou identificador livre (simulador).</summary>
    public string? Address { get; set; }

    public string? Unit { get; set; }

    public int Decimals { get; set; } = 2;

    /// <summary>Limites de engenharia esperados (informativos e usados por validações/alarmes futuros).</summary>
    public double? MinValue { get; set; }

    public double? MaxValue { get; set; }

    /// <summary>Intervalo de aquisição próprio. Nulo = usa o intervalo padrão do dispositivo.</summary>
    public int? AcquisitionIntervalMs { get; set; }

    /// <summary>Intervalo de armazenamento (políticas periódica e por evento). Nulo = 1 s.</summary>
    public int? StorageIntervalMs { get; set; }

    public ScalingMode ScalingMode { get; set; } = ScalingMode.None;

    public double Factor { get; set; } = 1;

    public double Offset { get; set; }

    public double RawMin { get; set; }

    public double RawMax { get; set; } = 27648;

    public double EngineeringMin { get; set; }

    public double EngineeringMax { get; set; } = 100;

    /// <summary>Deadband absoluto do armazenamento (políticas por deadband e híbrida).</summary>
    public double Deadband { get; set; }

    /// <summary>Tempo sem atualização para a qualidade virar STALE. Nulo = 3 × intervalo de aquisição.</summary>
    public int? StaleTimeoutMs { get; set; }

    public bool Enabled { get; set; } = true;

    public bool StoreHistory { get; set; }

    public bool AllowWrite { get; set; }

    public bool AlarmsEnabled { get; set; }

    /// <summary>Destinos de armazenamento: "local" e/ou Ids de bancos externos. Ver <see cref="Storage.StorageTargetSet"/>.</summary>
    public string? StorageTargets { get; set; }

    /// <summary>Política de gravação, retenção e limite de registros em JSON. Ver <see cref="Storage.VariableStorageSettings"/>.</summary>
    public string? StorageSettingsJson { get; set; }

    /// <summary>Configuração específica do protocolo em JSON (MQTT: caminho JSON, timestamp de origem, tópico de escrita).</summary>
    public string? ProtocolSettingsJson { get; set; }

    /// <summary>Configuração do sinal, quando o dispositivo é o simulador interno.</summary>
    public SimulatorSignalSettings? Simulation { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public int EffectiveIntervalMs(int devicePollingIntervalMs) => AcquisitionIntervalMs ?? devicePollingIntervalMs;

    public int EffectiveStaleTimeoutMs(int devicePollingIntervalMs) =>
        StaleTimeoutMs ?? Math.Max(3 * EffectiveIntervalMs(devicePollingIntervalMs), 2000);

    public Variable CloneAsNew(string newName, Guid? deviceId = null) => new()
    {
        DeviceId = deviceId ?? DeviceId,
        Name = newName,
        Description = Description,
        Group = Group,
        DataType = DataType,
        Address = Address,
        Unit = Unit,
        Decimals = Decimals,
        MinValue = MinValue,
        MaxValue = MaxValue,
        AcquisitionIntervalMs = AcquisitionIntervalMs,
        StorageIntervalMs = StorageIntervalMs,
        ScalingMode = ScalingMode,
        Factor = Factor,
        Offset = Offset,
        RawMin = RawMin,
        RawMax = RawMax,
        EngineeringMin = EngineeringMin,
        EngineeringMax = EngineeringMax,
        Deadband = Deadband,
        StaleTimeoutMs = StaleTimeoutMs,
        Enabled = Enabled,
        StoreHistory = StoreHistory,
        AllowWrite = false, // escrita nunca é herdada: precisa ser habilitada explicitamente
        AlarmsEnabled = AlarmsEnabled,
        StorageTargets = StorageTargets,
        StorageSettingsJson = StorageSettingsJson,
        ProtocolSettingsJson = ProtocolSettingsJson,
        Simulation = Simulation,
    };
}
