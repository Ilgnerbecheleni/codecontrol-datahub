using CodeControl.DataHub.Application.Hub;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using CodeControl.DataHub.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace CodeControl.DataHub.Infrastructure.Tests.Messaging;

public class ChannelReadingBusTests
{
    [Fact]
    public void EverySubscriberGetsEveryReading()
    {
        using var bus = NewBus(capacity: 10);
        var a = bus.Subscribe("a");
        var b = bus.Subscribe("b");

        bus.Publish(NewReading(1));
        bus.Publish(NewReading(2));

        a.Count.ShouldBe(2);
        b.Count.ShouldBe(2);
    }

    [Fact]
    public void FullQueue_DropsOldestOnlyForThatSubscriber()
    {
        using var bus = NewBus(capacity: 2);
        var slow = bus.Subscribe("slow");

        for (var i = 1; i <= 5; i++)
        {
            bus.Publish(NewReading(i));
        }

        slow.TryRead(out var first).ShouldBeTrue();
        first!.Value.Number.ShouldBe(4); // 1, 2 e 3 descartadas
        bus.DroppedFor("slow").ShouldBe(3);
    }

    private static ChannelReadingBus NewBus(int capacity) =>
        new(Options.Create(new DataHubOptions { SubscriberCapacity = capacity }), NullLogger<ChannelReadingBus>.Instance);

    internal static Reading NewReading(double value, DeviceId? device = null, VariableId? variable = null,
        Quality quality = Quality.Good, DateTimeOffset? at = null) =>
        new(device ?? DeviceId.New(), variable ?? VariableId.New(),
            quality == Quality.Good ? ReadingValue.FromNumber(value) : ReadingValue.None, quality, at ?? DateTimeOffset.UnixEpoch);
}

public class InMemoryLastValueCacheTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly DeviceId _device = DeviceId.New();
    private readonly VariableId _variable = VariableId.New();

    [Fact]
    public void ReturnsLatest_AndMarksStaleWhenOld()
    {
        var cache = new InMemoryLastValueCache(_time);
        cache.Update(ChannelReadingBusTests.NewReading(1, _device, _variable, at: _time.GetUtcNow()), TimeSpan.FromSeconds(3));
        cache.Update(ChannelReadingBusTests.NewReading(2, _device, _variable, at: _time.GetUtcNow()), TimeSpan.FromSeconds(3));

        cache.Get(_device, _variable)!.Value.Number.ShouldBe(2);
        cache.Get(_device, _variable)!.Quality.ShouldBe(Quality.Good);

        _time.Advance(TimeSpan.FromSeconds(4));

        cache.Get(_device, _variable)!.Quality.ShouldBe(Quality.Stale);
    }

    [Fact]
    public void BadReading_KeepsLastGoodValueWithNewQuality()
    {
        var cache = new InMemoryLastValueCache(_time);
        cache.Update(ChannelReadingBusTests.NewReading(7, _device, _variable, at: _time.GetUtcNow()), TimeSpan.FromSeconds(3));

        cache.Update(ChannelReadingBusTests.NewReading(0, _device, _variable, Quality.Timeout, _time.GetUtcNow()), TimeSpan.FromSeconds(3));

        var latest = cache.Get(_device, _variable)!;
        latest.Quality.ShouldBe(Quality.Timeout);
        latest.Value.Number.ShouldBe(7);
    }

    [Fact]
    public void GetByDevice_ReturnsOnlyThatDevice()
    {
        var cache = new InMemoryLastValueCache(_time);
        cache.Update(ChannelReadingBusTests.NewReading(1, _device), TimeSpan.FromSeconds(1));
        cache.Update(ChannelReadingBusTests.NewReading(2, _device), TimeSpan.FromSeconds(1));
        cache.Update(ChannelReadingBusTests.NewReading(3), TimeSpan.FromSeconds(1));

        cache.GetByDevice(_device).Count.ShouldBe(2);
    }
}
