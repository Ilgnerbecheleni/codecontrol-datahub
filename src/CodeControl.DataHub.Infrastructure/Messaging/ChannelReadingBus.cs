using System.Collections.Immutable;
using System.Threading.Channels;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Hub;
using CodeControl.DataHub.Domain.Readings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeControl.DataHub.Infrastructure.Messaging;

/// <summary>
/// Barramento em memória com System.Threading.Channels. Cada assinante tem uma fila limitada própria.
/// Fila cheia descarta a leitura mais antiga daquele assinante: preferimos perder um ponto antigo
/// a bloquear a aquisição de todos os devices por causa de um consumidor lento.
/// </summary>
public sealed partial class ChannelReadingBus(IOptions<DataHubOptions> options, ILogger<ChannelReadingBus> logger)
    : IReadingBus, IDisposable
{
    private ImmutableList<Subscriber> _subscribers = [];

    public void Publish(Reading reading)
    {
        foreach (var subscriber in _subscribers)
        {
            subscriber.Channel.Writer.TryWrite(reading);
        }
    }

    public ChannelReader<Reading> Subscribe(string consumerName)
    {
        Subscriber? subscriber = null;
        var channel = Channel.CreateBounded<Reading>(
            new BoundedChannelOptions(options.Value.SubscriberCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            _ => subscriber!.OnDropped());
        subscriber = new Subscriber(consumerName, channel, this);
        ImmutableInterlocked.Update(ref _subscribers, list => list.Add(subscriber));
        return channel.Reader;
    }

    public long DroppedFor(string consumerName) =>
        _subscribers.Where(s => s.Name == consumerName).Sum(s => Interlocked.Read(ref s.Dropped));

    public void Dispose()
    {
        foreach (var s in _subscribers)
        {
            s.Channel.Writer.TryComplete();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fila do consumidor {Consumer} cheia: {Dropped} leituras descartadas até agora")]
    private partial void LogDropped(string consumer, long dropped);

    private sealed class Subscriber(string name, Channel<Reading> channel, ChannelReadingBus bus)
    {
        public long Dropped;

        public string Name { get; } = name;

        public Channel<Reading> Channel { get; } = channel;

        public void OnDropped()
        {
            var total = Interlocked.Increment(ref Dropped);
            if (total == 1 || total % 1000 == 0)
            {
                bus.LogDropped(Name, total);
            }
        }
    }
}
