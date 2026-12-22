using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using Dapper;

namespace CodeControl.Historian.Local;

/// <summary>O que a consulta precisa saber de cada variável (do cadastro, ou do próprio histórico se ela foi excluída).</summary>
public sealed record HistoryVariableInfo(Guid Id, string Name, string Device, string? Unit, DataType DataType, int Decimals);

/// <summary>
/// Consultas do histórico local para a tela de históricos (seção 20). A agregação é feita no SQLite (índice
/// VariableId + TimestampUtc); as estatísticas usam todos os registros do período, não os pontos reduzidos.
/// </summary>
public static class HistoryReader
{
    /// <summary>Limite de pontos por série, mesmo com intervalo escolhido pelo usuário (protege a memória da interface).</summary>
    public const int MaxPointsPerSeries = 20_000;

    public const int MaxRawPage = 50_000;

    private static readonly long[] NiceBuckets =
    [
        1_000, 2_000, 5_000, 10_000, 15_000, 30_000,
        60_000, 120_000, 300_000, 600_000, 900_000, 1_800_000,
        3_600_000, 7_200_000, 10_800_000, 21_600_000, 43_200_000, 86_400_000, 604_800_000,
    ];

    // CAST: no SQLite o tipo de uma expressão varia por linha (INTEGER ou REAL); o Dapper gera o leitor pelo tipo da
    // primeira linha e falharia nas seguintes. Sempre REAL evita isso (inteiros até 2^53 são exatos em double).
    private const string ValueExpression = "CAST(COALESCE(NumericValue, IntegerValue, BooleanValue) AS REAL)";

    /// <summary>Intervalo "bonito" (1 s, 5 s, 1 min, 15 min, 1 h…) para caber em <paramref name="maxPoints"/> pontos.</summary>
    public static long AutoBucket(long spanMs, int maxPoints)
    {
        var target = Math.Max(1, spanMs / Math.Max(1, maxPoints));
        foreach (var bucket in NiceBuckets)
        {
            if (bucket >= target)
            {
                return bucket;
            }
        }

        return (target + NiceBuckets[^1] - 1) / NiceBuckets[^1] * NiceBuckets[^1];
    }

    public static HistoryResult Query(HistoryDatabase db, HistoryQuery query, Func<Guid, HistoryVariableInfo?> info)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(info);
        if (query.To <= query.From)
        {
            return new HistoryResult(query.From, query.To, 0, [], "A data final deve ser depois da data inicial.");
        }

        var from = query.From.ToUnixTimeMilliseconds();
        var to = query.To.ToUnixTimeMilliseconds();
        var maxPoints = Math.Clamp(query.MaxPoints, 10, MaxPointsPerSeries);
        using var connection = db.Open();
        var series = new List<HistorySeries>();
        long resultBucket = 0;
        foreach (var id in query.VariableIds.Distinct())
        {
            var meta = info(id);
            if (meta is null || db.KeyOf(id) is not { } key)
            {
                continue; // variável sem nenhum registro no histórico local
            }

            var numeric = meta.DataType.IsNumeric() || meta.DataType == DataType.Boolean;
            var count = connection.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM History WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to;",
                new { key, from, to });

            // Sem agregação quando cabe (ou quando pedido e cabe); senão, o intervalo é aumentado até caber.
            long bucket = query.BucketMs switch
            {
                null => count <= maxPoints ? 0 : AutoBucket(to - from, maxPoints),
                0 => count <= maxPoints ? 0 : AutoBucket(to - from, maxPoints),
                { } b => (to - from) / Math.Max(1, b) > MaxPointsPerSeries ? AutoBucket(to - from, MaxPointsPerSeries) : Math.Max(1, b),
            };

            var points = !numeric
                ? []
                : bucket == 0
                    ? RawPoints(connection, key, from, to)
                    : AggregatePoints(connection, key, from, to, bucket);
            resultBucket = Math.Max(resultBucket, bucket);
            series.Add(new HistorySeries(
                id, meta.Name, meta.Device, meta.Unit, meta.DataType.ToString(), meta.DataType == DataType.Boolean, numeric, meta.Decimals,
                bucket, points, Statistics(connection, key, from, to, meta.DataType)));
        }

        return new HistoryResult(query.From, query.To, resultBucket, series, null);
    }

    private static List<HistoryPoint> RawPoints(System.Data.Common.DbConnection connection, long key, long from, long to) =>
        connection.Query<(long T, double? X, long Q)>(
                $"SELECT TimestampUtc, {ValueExpression}, Quality FROM History WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to ORDER BY TimestampUtc;",
                new { key, from, to })
            .Where(r => r.X is not null)
            .Select(r => new HistoryPoint(r.T, r.X!.Value, r.X.Value, r.X.Value, 1, r.Q == (long)DataQuality.Good ? 0 : 1))
            .ToList();

    private static List<HistoryPoint> AggregatePoints(System.Data.Common.DbConnection connection, long key, long from, long to, long bucket) =>
        connection.Query<(long K, double? Avg, double? Min, double? Max, long N, long Bad)>(
                $"""
                SELECT TimestampUtc / @bucket AS K, AVG(x), MIN(x), MAX(x), COUNT(x), SUM(CASE WHEN Quality <> @good THEN 1 ELSE 0 END)
                FROM (SELECT TimestampUtc, Quality, {ValueExpression} AS x FROM History
                      WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to)
                GROUP BY K ORDER BY K;
                """,
                new { key, from, to, bucket, good = (int)DataQuality.Good })
            .Where(r => r.N > 0)
            .Select(r => new HistoryPoint(r.K * bucket, r.Avg!.Value, r.Min!.Value, r.Max!.Value, (int)r.N, (int)r.Bad))
            .ToList();

    private static HistoryStatistics Statistics(System.Data.Common.DbConnection connection, long key, long from, long to, DataType type)
    {
        var p = new { key, from, to, good = (int)DataQuality.Good };
        var agg = connection.QuerySingle<(long N, double? Min, double? Max, double? Avg, long Total, long Bad)>(
            $"""
            SELECT COUNT(x), MIN(x), MAX(x), AVG(x), COUNT(1), SUM(CASE WHEN Quality <> @good THEN 1 ELSE 0 END)
            FROM (SELECT Quality, {ValueExpression} AS x FROM History WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to);
            """,
            p);
        double? stdDev = null;
        if (agg.N > 1 && agg.Avg is { } avg)
        {
            // Segunda passada com a média conhecida: evita o cancelamento numérico de E[x²] − E[x]².
            var sumSq = connection.ExecuteScalar<double?>(
                $"SELECT SUM(({ValueExpression} - @avg) * ({ValueExpression} - @avg)) FROM History WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to AND {ValueExpression} IS NOT NULL;",
                new { key, from, to, avg });
            stdDev = sumSq is { } s ? Math.Sqrt(s / agg.N) : null;
        }

        var last = connection.QueryFirstOrDefault<(long T, double? X, string? S)?>(
            $"""
            SELECT TimestampUtc, {ValueExpression}, StringValue FROM History
            WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to AND ({ValueExpression} IS NOT NULL OR StringValue IS NOT NULL)
            ORDER BY TimestampUtc DESC LIMIT 1;
            """,
            p);

        long? onTime = null, activations = null;
        if (type == DataType.Boolean)
        {
            (onTime, activations) = DigitalTotals(connection, key, from, to);
        }

        var lastText = last?.S ?? (last?.X is { } lx ? lx.ToString(CultureInfo.InvariantCulture) : null);
        return new HistoryStatistics(
            agg.N, agg.Min, agg.Max, agg.Avg, stdDev, last?.X, lastText,
            last is { } l ? DateTimeOffset.FromUnixTimeMilliseconds(l.T) : null,
            agg.Bad, onTime, activations);
    }

    /// <summary>
    /// Tempo ligado e acionamentos (bordas 0→1) no período. O estado vale até o registro seguinte (gravação por
    /// alteração grava só as mudanças); o estado anterior ao início do período também conta. Leituras ruins
    /// (sem valor) não mudam o estado: nada é inventado, só não interrompe a contagem.
    /// </summary>
    internal static (long OnTimeMs, long Activations) DigitalTotals(System.Data.Common.DbConnection connection, long key, long from, long to)
    {
        var before = connection.ExecuteScalar<long?>(
            "SELECT BooleanValue FROM History WHERE VariableId = @key AND TimestampUtc < @from AND BooleanValue IS NOT NULL ORDER BY TimestampUtc DESC LIMIT 1;",
            new { key, from });
        var state = before == 1;
        var since = from;
        long onTime = 0, activations = 0;
        var end = Math.Min(to, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        foreach (var (t, v) in connection.Query<(long T, long V)>(
                     "SELECT TimestampUtc, BooleanValue FROM History WHERE VariableId = @key AND TimestampUtc >= @from AND TimestampUtc < @to AND BooleanValue IS NOT NULL ORDER BY TimestampUtc;",
                     new { key, from, to },
                     buffered: false))
        {
            var value = v != 0;
            if (state)
            {
                onTime += t - since;
            }

            if (value && !state)
            {
                activations++;
            }

            state = value;
            since = t;
        }

        if (state && end > since)
        {
            onTime += end - since;
        }

        return (onTime, activations);
    }

    public static HistoryRawPage ReadRaw(HistoryDatabase db, HistoryRawRequest request)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(request);
        var keys = new Dictionary<long, Guid>();
        foreach (var id in request.VariableIds.Distinct())
        {
            if (db.KeyOf(id) is { } key)
            {
                keys[key] = id;
            }
        }

        if (keys.Count == 0)
        {
            return new HistoryRawPage([], request.AfterT, request.AfterRecordId, false, null);
        }

        var limit = Math.Clamp(request.Limit, 1, MaxRawPage);
        using var connection = db.Open();
        var rows = connection.Query<(long RecordId, long VariableId, long T, double? N, long? I, long? B, string? S, long Q)>(
                """
                SELECT RecordId, VariableId, TimestampUtc, NumericValue, IntegerValue, BooleanValue, StringValue, Quality FROM History
                WHERE VariableId IN @keys AND TimestampUtc >= @from AND TimestampUtc < @to
                  AND (TimestampUtc > @afterT OR (TimestampUtc = @afterT AND RecordId > @afterId))
                ORDER BY TimestampUtc, RecordId LIMIT @take;
                """,
                new
                {
                    keys = keys.Keys.ToArray(),
                    from = request.From.ToUnixTimeMilliseconds(),
                    to = request.To.ToUnixTimeMilliseconds(),
                    afterT = request.AfterT,
                    afterId = request.AfterRecordId,
                    take = limit + 1,
                })
            .ToList();
        var hasMore = rows.Count > limit;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var result = rows.Select(r => new HistoryRawRow(
                r.RecordId, keys[r.VariableId], r.T, r.N ?? r.I ?? r.B, r.S, QualityText.Of((DataQuality)r.Q)))
            .ToList();
        return rows.Count == 0
            ? new HistoryRawPage([], request.AfterT, request.AfterRecordId, false, null)
            : new HistoryRawPage(result, rows[^1].T, rows[^1].RecordId, hasMore, null);
    }
}
