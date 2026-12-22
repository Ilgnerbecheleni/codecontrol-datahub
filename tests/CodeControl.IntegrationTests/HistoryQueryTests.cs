using CodeControl.Contracts;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Historian.Local;

namespace CodeControl.IntegrationTests;

/// <summary>Consulta do histórico local (etapa 6): agregação, estatísticas, digitais e leitura paginada.</summary>
public sealed class HistoryQueryTests : IAsyncLifetime
{
    // Múltiplo de 10 s, para os intervalos alinhados ao relógio coincidirem com o início dos dados.
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    private readonly VariableMeta _analog = new(Guid.NewGuid(), Guid.NewGuid(), "CLP", "Temperatura", null, DataType.Float64, "°C");
    private readonly VariableMeta _digital = new(Guid.NewGuid(), Guid.NewGuid(), "CLP", "Bomba", null, DataType.Boolean, null);
    private TestEnvironment _env = null!;

    private HistoryDatabase History => _env.Get<StorageRuntimeService>().History;

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
        History.Initialize();
        History.SyncVariables([_analog, _digital]);
        var records = new List<HistoryRecord>();
        for (var i = 0; i < 100; i++)
        {
            records.Add(new HistoryRecord(Guid.NewGuid(), _analog.Id, T0.AddSeconds(i), VariableValue.FromNumber(i), i == 50 ? DataQuality.Stale : DataQuality.Good));
        }

        // Ligada antes do período, desliga em 10 s, liga em 20 s, desliga em 30 s.
        records.Add(new HistoryRecord(Guid.NewGuid(), _digital.Id, T0.AddSeconds(-5), VariableValue.FromBoolean(true), DataQuality.Good));
        records.Add(new HistoryRecord(Guid.NewGuid(), _digital.Id, T0.AddSeconds(10), VariableValue.FromBoolean(false), DataQuality.Good));
        records.Add(new HistoryRecord(Guid.NewGuid(), _digital.Id, T0.AddSeconds(20), VariableValue.FromBoolean(true), DataQuality.Good));
        records.Add(new HistoryRecord(Guid.NewGuid(), _digital.Id, T0.AddSeconds(30), VariableValue.FromBoolean(false), DataQuality.Good));
        History.Insert(records, id => id == _digital.Id ? DataType.Boolean : DataType.Float64).Written.ShouldBe(104);
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private HistoryVariableInfo? Info(Guid id) => History.MetaOf(id) is { } m ? new HistoryVariableInfo(id, m.Name, m.DeviceName, m.Unit, m.DataType, 1) : null;

    [Fact]
    public void LongPeriod_IsReducedToBuckets_KeepingPeaks_AndStatisticsUseAllRecords()
    {
        var result = HistoryReader.Query(History, new HistoryQuery([_analog.Id], T0, T0.AddSeconds(100), MaxPoints: 10), Info);

        result.Error.ShouldBeNull();
        var series = result.Series.ShouldHaveSingleItem();
        series.BucketMs.ShouldBe(10_000);
        series.Points.Count.ShouldBe(10);
        series.Points[3].T.ShouldBe(T0.AddSeconds(30).ToUnixTimeMilliseconds());
        series.Points[3].Min.ShouldBe(30);
        series.Points[3].Max.ShouldBe(39);
        series.Points[3].Avg.ShouldBe(34.5, 1e-9);
        series.Points[5].BadCount.ShouldBe(1); // o registro STALE fica marcado no intervalo dele

        var stats = series.Statistics;
        stats.Count.ShouldBe(100);
        stats.Min.ShouldBe(0);
        stats.Max.ShouldBe(99);
        stats.Avg!.Value.ShouldBe(49.5, 1e-9);
        stats.StdDev!.Value.ShouldBe(Math.Sqrt((100.0 * 100 - 1) / 12), 1e-9);
        stats.Last.ShouldBe(99);
        stats.LastTime.ShouldBe(T0.AddSeconds(99));
        stats.BadCount.ShouldBe(1);
        stats.OnTimeMs.ShouldBeNull();
    }

    [Fact]
    public void ShortPeriod_ReturnsRawPoints()
    {
        var series = HistoryReader.Query(History, new HistoryQuery([_analog.Id], T0, T0.AddSeconds(20)), Info).Series.ShouldHaveSingleItem();

        series.BucketMs.ShouldBe(0);
        series.Points.Count.ShouldBe(20);
        series.Points.Select(p => p.Avg).ShouldBe([.. Enumerable.Range(0, 20).Select(i => (double)i)]);
    }

    [Fact]
    public void MixedIntegerAndRealRows_AreReadForRawAndAggregatedQueries()
    {
        // Mudar o tipo da variável (inteiro → real) deixa linhas em colunas diferentes; o leitor não pode quebrar.
        var mixed = new VariableMeta(Guid.NewGuid(), Guid.NewGuid(), "CLP", "Contador", null, DataType.Int32, null);
        History.SyncVariables([_analog, _digital, mixed]);
        History.Insert([new HistoryRecord(Guid.NewGuid(), mixed.Id, T0, VariableValue.FromNumber(5), DataQuality.Good)], _ => DataType.Int32);
        History.Insert([new HistoryRecord(Guid.NewGuid(), mixed.Id, T0.AddSeconds(1), VariableValue.FromNumber(6.5), DataQuality.Good)], _ => DataType.Float64);
        History.Insert([new HistoryRecord(Guid.NewGuid(), mixed.Id, T0.AddSeconds(2), VariableValue.FromNumber(7), DataQuality.Good)], _ => DataType.Int32);

        var raw = HistoryReader.Query(History, new HistoryQuery([mixed.Id], T0, T0.AddSeconds(10)), Info).Series.ShouldHaveSingleItem();
        raw.Points.Select(p => p.Avg).ShouldBe([5, 6.5, 7]);
        var aggregated = HistoryReader.Query(History, new HistoryQuery([mixed.Id], T0, T0.AddSeconds(10), BucketMs: 10_000), Info).Series.ShouldHaveSingleItem();
        aggregated.Points.ShouldHaveSingleItem().Avg.ShouldBe(6.166666666666667, 1e-9);
        raw.Statistics.Max.ShouldBe(7);
    }

    [Fact]
    public void Digital_CountsOnTimeFromPreviousState_AndRisingEdges()
    {
        var series = HistoryReader.Query(History, new HistoryQuery([_digital.Id], T0, T0.AddSeconds(40)), Info).Series.ShouldHaveSingleItem();

        series.IsDigital.ShouldBeTrue();
        series.Statistics.OnTimeMs.ShouldBe(20_000); // 0–10 s (estado anterior) + 20–30 s
        series.Statistics.Activations.ShouldBe(1);   // só a borda 0→1 em 20 s
        series.Statistics.Count.ShouldBe(3);
    }

    [Fact]
    public void RawPages_CoverEveryRecordOnce_InTimeOrder()
    {
        var all = new List<HistoryRawRow>();
        var request = new HistoryRawRequest([_analog.Id, _digital.Id], T0.AddMinutes(-1), T0.AddMinutes(5), Limit: 30);
        while (true)
        {
            var page = HistoryReader.ReadRaw(History, request);
            page.Error.ShouldBeNull();
            all.AddRange(page.Rows);
            if (!page.HasMore)
            {
                break;
            }

            request = request with { AfterT = page.LastT, AfterRecordId = page.LastRecordId };
        }

        all.Count.ShouldBe(104);
        all.Select(r => r.RecordId).Distinct().Count().ShouldBe(104);
        all.Select(r => r.T).ShouldBeInOrder();
        all.Single(r => r.VariableId == _analog.Id && r.T == T0.AddSeconds(50).ToUnixTimeMilliseconds()).Quality.ShouldBe("STALE");
        all.First(r => r.VariableId == _digital.Id).Number.ShouldBe(1);
    }

    [Fact]
    public void UnknownVariable_AndInvertedPeriod_AreHandled()
    {
        HistoryReader.Query(History, new HistoryQuery([Guid.NewGuid()], T0, T0.AddSeconds(10)), Info).Series.ShouldBeEmpty();
        HistoryReader.Query(History, new HistoryQuery([_analog.Id], T0, T0), Info).Error.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(60_000, 2000, 1_000)]
    [InlineData(3_600_000, 2000, 2_000)]
    [InlineData(86_400_000, 2000, 60_000)]
    [InlineData(30L * 86_400_000, 2000, 1_800_000)]
    public void AutoBucket_PicksNiceIntervals(long span, int maxPoints, long expected) =>
        HistoryReader.AutoBucket(span, maxPoints).ShouldBe(expected);
}
