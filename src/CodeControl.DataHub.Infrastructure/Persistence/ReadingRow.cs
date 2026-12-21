using CodeControl.DataHub.Domain.Readings;

namespace CodeControl.DataHub.Infrastructure.Persistence;

/// <summary>
/// Linha da tabela de leituras. Modelo de persistência separado do domínio: <see cref="Reading"/>
/// é imutável e não tem Id; aqui otimizamos para gravação em massa e consulta por período.
/// Datas em UTC (DateTime) porque o SQLite não compara DateTimeOffset em consultas.
/// </summary>
public sealed class ReadingRow
{
    public long Id { get; set; }

    public Guid DeviceId { get; set; }

    public Guid VariableId { get; set; }

    public ValueKind ValueKind { get; set; }

    public double? NumberValue { get; set; }

    public bool? BoolValue { get; set; }

    public string? TextValue { get; set; }

    public Quality Quality { get; set; }

    public DateTime ReceivedAt { get; set; }

    public DateTime? SourceTimestamp { get; set; }
}
