using System.Collections.Concurrent;
using System.Threading.Channels;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Persistence;
using CodeControl.DataHub.Application.Tests.Acquisition;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Hub;

public sealed class BatchingReadingWriterTests : IAsyncDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly TestBus _bus = new();
    private readonly FakeRepository _repository = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly BatchingReadingWriter _sut;
    private Task _running = Task.CompletedTask;

    public BatchingReadingWriterTests() =>
        _sut = new BatchingReadingWriter(_repository, _bus, _time, Options.Create(new BatchOptions
        {
            MaxSize = 10,
            FlushInterval = TimeSpan.FromSeconds(2),
            MaxPending = 25,
            RetryDelay = TimeSpan.FromSeconds(1),
            MaxRetryDelay = TimeSpan.FromSeconds(4),
        }), NullLogger<BatchingReadingWriter>.Instance);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _stop.Dispose();
    }

    [Fact]
    public async Task FlushesWhenBatchIsFull()
    {
        Start();
        Publish(25);

        await Eventually.True(() => _repository.Batches.Count == 2, "dois lotes cheios");
        _repository.Batches.ShouldAllBe(b => b.Count == 10);
        _repository.Total.ShouldBe(20); // 5 restantes esperam o tempo
    }

    [Fact]
    public async Task FlushesPartialBatchAfterInterval()
    {
        Start();
        Publish(3);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _repository.Total.ShouldBe(0);

        await Eventually.AdvanceUntil(_time, TimeSpan.FromMilliseconds(500), () => _repository.Total == 3, "flush por tempo");
    }

    [Fact]
    public async Task DatabaseDown_KeepsReadingsAndRetries()
    {
        _repository.FailNext = 2;
        Start();
        Publish(10);

        await Eventually.True(() => _repository.Attempts == 1, "primeira tentativa");
        await Eventually.AdvanceUntil(_time, TimeSpan.FromMilliseconds(500), () => _repository.Total == 10, "grava após o banco voltar");

        _repository.Attempts.ShouldBe(3);
        _sut.Dropped.ShouldBe(0);
    }

    [Fact]
    public async Task DatabaseDown_TooLong_DropsOldestAboveLimit()
    {
        _repository.FailNext = int.MaxValue;
        Start();
        Publish(40);

        await Eventually.True(() => _sut.Dropped == 15, "descarta acima de MaxPending (25)");
    }

    [Fact]
    public async Task Stop_FlushesWhatIsBuffered()
    {
        Start();
        Publish(4);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        await _stop.CancelAsync();
        await _running;

        _repository.Total.ShouldBe(4);
    }

    private void Start() => _running = _sut.RunAsync(_stop.Token);

    private void Publish(int count)
    {
        var device = DeviceId.New();
        for (var i = 0; i < count; i++)
        {
            _bus.Publish(new Reading(device, VariableId.New(), ReadingValue.FromNumber(i), Quality.Good, _time.GetUtcNow()));
        }
    }

    private sealed class TestBus : IReadingBus
    {
        private readonly Channel<Reading> _channel = Channel.CreateUnbounded<Reading>();

        public void Publish(Reading reading) => _channel.Writer.TryWrite(reading);

        public ChannelReader<Reading> Subscribe(string consumerName) => _channel.Reader;
    }

    private sealed class FakeRepository : IReadingRepository
    {
        private int _attempts;

        public int FailNext { get; set; }

        public int Attempts => _attempts;

        public ConcurrentQueue<IReadOnlyCollection<Reading>> Batches { get; } = new();

        public int Total => Batches.Sum(b => b.Count);

        public Task AddBatchAsync(IReadOnlyCollection<Reading> readings, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (FailNext > 0)
            {
                FailNext--;
                throw new InvalidOperationException("banco fora do ar");
            }

            Batches.Enqueue([.. readings]);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Reading>> QueryAsync(ReadingQuery query, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) => throw new NotSupportedException();
    }
}
