using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Hub;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Hub;

public class DataHubServiceTests
{
    private readonly IReadingBus _bus = Substitute.For<IReadingBus>();
    private readonly ILastValueCache _cache = Substitute.For<ILastValueCache>();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly DataHubService _sut;

    public DataHubServiceTests() =>
        _sut = new DataHubService(_bus, _cache, _time, Options.Create(new DataHubOptions { StaleFactor = 3 }));

    [Fact]
    public async Task Ingest_NormalizesUpdatesCacheAndPublishes()
    {
        var variable = ReadingNormalizerTests.Var(DataType.Int16, Scaling.Create(2, 0).Value);
        var device = ReadingNormalizerTests.Device(variable);

        await _sut.IngestAsync(device, [new RawReading(variable.Id, ReadingValue.FromNumber(21), Quality.Good)], TestContext.Current.CancellationToken);

        _bus.Received(1).Publish(Arg.Is<Reading>(r => r.Value.Number == 42 && r.ReceivedAt == _time.GetUtcNow()));
        _cache.Received(1).Update(Arg.Is<Reading>(r => r.VariableId == variable.Id), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Ingest_UnknownVariable_IsIgnored()
    {
        var device = ReadingNormalizerTests.Device(ReadingNormalizerTests.Var(DataType.Int16));

        await _sut.IngestAsync(device, [new RawReading(VariableId.New(), ReadingValue.FromNumber(1), Quality.Good)], TestContext.Current.CancellationToken);

        _bus.DidNotReceiveWithAnyArgs().Publish(default!);
    }
}
