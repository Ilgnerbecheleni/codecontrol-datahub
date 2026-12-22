namespace CodeControl.Contracts;

// Consulta do histórico (etapa 6). O motor lê o history.db e agrega por intervalo; a interface só desenha,
// calcula o alinhamento da exportação e grava os arquivos.

/// <summary>
/// Pedido de série agregada para o gráfico. <paramref name="BucketMs"/> nulo = automático: o motor escolhe um
/// intervalo para no máximo <paramref name="MaxPoints"/> pontos por variável. Zero = sem agregação (dados brutos,
/// até <paramref name="MaxPoints"/> pontos).
/// </summary>
public sealed record HistoryQuery(IReadOnlyList<Guid> VariableIds, DateTimeOffset From, DateTimeOffset To, long? BucketMs = null, int MaxPoints = 2000);

/// <summary>
/// Um ponto agregado: o intervalo começa em <paramref name="T"/> (unix ms, UTC). Mínimo e máximo preservam os picos
/// quando um período longo é reduzido; a média é a linha principal.
/// </summary>
public sealed record HistoryPoint(long T, double Avg, double Min, double Max, int Count, int BadCount);

/// <summary>Estatísticas no período inteiro, calculadas sobre os registros brutos (não sobre os pontos reduzidos).</summary>
public sealed record HistoryStatistics(
    long Count,
    double? Min,
    double? Max,
    double? Avg,
    double? StdDev,
    double? Last,
    string? LastText,
    DateTimeOffset? LastTime,
    long BadCount,
    long? OnTimeMs,
    long? Activations);

public sealed record HistorySeries(
    Guid VariableId,
    string Name,
    string Device,
    string? Unit,
    string DataType,
    bool IsDigital,
    bool IsNumeric,
    int Decimals,
    long BucketMs,
    IReadOnlyList<HistoryPoint> Points,
    HistoryStatistics Statistics);

public sealed record HistoryResult(DateTimeOffset From, DateTimeOffset To, long BucketMs, IReadOnlyList<HistorySeries> Series, string? Error);

/// <summary>
/// Leitura paginada dos registros brutos (tabela e exportação), em ordem de horário. A próxima página continua
/// depois de (<paramref name="AfterT"/>, <paramref name="AfterRecordId"/>), devolvidos pela página anterior.
/// </summary>
public sealed record HistoryRawRequest(IReadOnlyList<Guid> VariableIds, DateTimeOffset From, DateTimeOffset To, long AfterT = long.MinValue, long AfterRecordId = 0, int Limit = 20_000);

/// <summary>Um registro bruto: valor numérico (booleano = 0/1) ou texto, e a qualidade gravada.</summary>
public sealed record HistoryRawRow(long RecordId, Guid VariableId, long T, double? Number, string? Text, string Quality);

public sealed record HistoryRawPage(IReadOnlyList<HistoryRawRow> Rows, long LastT, long LastRecordId, bool HasMore, string? Error);
