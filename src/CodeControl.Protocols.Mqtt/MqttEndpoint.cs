using System.Buffers;
using System.Globalization;
using System.Text;
using CodeControl.Core.Mqtt;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;

namespace CodeControl.Protocols.Mqtt;

/// <summary>Mensagem recebida, já desacoplada dos tipos do MQTTnet.</summary>
/// <param name="Hops">Saltos entre DataHubs (propriedade <c>x-codecontrol-hops</c>, MQTT 5). 0 = veio de um equipamento.</param>
/// <param name="Origin">Instância de DataHub que publicou (<c>x-codecontrol-origin</c>), quando houver.</param>
public sealed record MqttInboundMessage(string Topic, byte[] Payload, int Qos, bool Retain, DateTimeOffset ReceivedAt, int Hops, string? Origin, string? ClientId);

public sealed record MqttOutboundMessage(string Topic, byte[] Payload, int Qos, bool Retain, int Hops = 0, string? Origin = null);

/// <summary>
/// Um broker em uso pelo DataHub: o interno (no próprio processo) ou uma conexão externa. Dispositivos,
/// republicações e o explorer compartilham o mesmo endpoint, e as assinaturas sobrevivem a reconexões.
/// </summary>
public interface IMqttEndpoint
{
    string Name { get; }

    bool IsConnected { get; }

    string? LastError { get; }

    /// <summary>Aguarda a conexão (o endpoint reconecta sozinho em segundo plano).</summary>
    Task WaitConnectedAsync(CancellationToken ct);

    /// <summary>Assina um filtro. O handler roda na thread de recepção: deve ser rápido e não lançar.</summary>
    IDisposable Subscribe(string filter, int qos, Action<MqttInboundMessage> handler);

    Task PublishAsync(MqttOutboundMessage message, CancellationToken ct);
}

internal static class MqttUserProperties
{
    public const string Origin = "x-codecontrol-origin";
    public const string Hops = "x-codecontrol-hops";

    public static (int Hops, string? Origin) Read(MqttApplicationMessage message)
    {
        var hops = 0;
        string? origin = null;
        if (message.UserProperties is { Count: > 0 } properties)
        {
            foreach (var property in properties)
            {
                if (property.Name == Hops && int.TryParse(Encoding.UTF8.GetString(property.ValueBuffer.Span), NumberStyles.None, CultureInfo.InvariantCulture, out var h))
                {
                    hops = h;
                }
                else if (property.Name == Origin)
                {
                    origin = Encoding.UTF8.GetString(property.ValueBuffer.Span);
                }
            }
        }

        return (hops, origin);
    }

    public static MqttApplicationMessage ToApplicationMessage(MqttOutboundMessage message)
    {
        var builder = new MqttApplicationMessageBuilder()
            .WithTopic(message.Topic)
            .WithPayload(message.Payload)
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)Math.Clamp(message.Qos, 0, 2))
            .WithRetainFlag(message.Retain);
        if (message.Origin is { } origin)
        {
            builder = builder
                .WithUserProperty(Origin, Encoding.UTF8.GetBytes(origin).AsMemory())
                .WithUserProperty(Hops, Encoding.UTF8.GetBytes(message.Hops.ToString(CultureInfo.InvariantCulture)).AsMemory());
        }

        return builder.Build();
    }

    public static MqttInboundMessage ToInbound(MqttApplicationMessage message, string? clientId, DateTimeOffset now)
    {
        var (hops, origin) = Read(message);
        return new MqttInboundMessage(message.Topic, message.Payload.ToArray(), (int)message.QualityOfServiceLevel, message.Retain, now, hops, origin, clientId);
    }
}

/// <summary>
/// Lista de assinaturas locais de um endpoint: vários consumidores podem assinar o mesmo filtro, e cada
/// mensagem é entregue a todos cujo filtro casar. Lista imutável trocada atomicamente: a recepção não trava.
/// </summary>
internal sealed class SubscriptionTable
{
    private readonly Lock _lock = new();
    private Entry[] _entries = [];

    public event Action<string, int>? FilterAdded;

    public event Action<string>? FilterRemoved;

    public IReadOnlyList<(string Filter, int Qos)> Filters
    {
        get
        {
            var entries = Volatile.Read(ref _entries);
            return entries.GroupBy(e => e.Filter, StringComparer.Ordinal).Select(g => (g.Key, g.Max(e => e.Qos))).ToList();
        }
    }

    public IDisposable Add(string filter, int qos, Action<MqttInboundMessage> handler)
    {
        var entry = new Entry(filter, qos, handler);
        bool isNew;
        lock (_lock)
        {
            isNew = !_entries.Any(e => e.Filter == filter && e.Qos >= qos);
            _entries = [.. _entries, entry];
        }

        if (isNew)
        {
            FilterAdded?.Invoke(filter, qos);
        }

        return new Remover(this, entry);
    }

    /// <summary>Entrega a mensagem a cada consumidor interessado. Exceção de um consumidor não afeta os outros.</summary>
    public int Dispatch(MqttInboundMessage message, Action<Exception>? onError = null)
    {
        var delivered = 0;
        foreach (var entry in Volatile.Read(ref _entries))
        {
            if (!MqttTopic.Matches(entry.Filter, message.Topic))
            {
                continue;
            }

            try
            {
                entry.Handler(message);
                delivered++;
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
            }
        }

        return delivered;
    }

    private void Remove(Entry entry)
    {
        bool last;
        lock (_lock)
        {
            _entries = [.. _entries.Where(e => !ReferenceEquals(e, entry))];
            last = !_entries.Any(e => e.Filter == entry.Filter);
        }

        if (last)
        {
            FilterRemoved?.Invoke(entry.Filter);
        }
    }

    private sealed record Entry(string Filter, int Qos, Action<MqttInboundMessage> Handler);

    private sealed class Remover(SubscriptionTable table, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                table.Remove(entry);
            }
        }
    }
}

/// <summary>Contadores de taxa (mensagens por segundo) calculados por janela.</summary>
internal sealed class RateMeter
{
    private long _total;
    private long _windowStartTicks = DateTimeOffset.UtcNow.UtcTicks;
    private long _windowStartCount;
    private double _rate;

    public long Total => Interlocked.Read(ref _total);

    public void Add(long count = 1) => Interlocked.Add(ref _total, count);

    public double PerSecond(DateTimeOffset now)
    {
        var start = Interlocked.Read(ref _windowStartTicks);
        var elapsed = (now.UtcTicks - start) / (double)TimeSpan.TicksPerSecond;
        if (elapsed >= 1)
        {
            var total = Total;
            _rate = (total - Interlocked.Exchange(ref _windowStartCount, total)) / elapsed;
            Interlocked.Exchange(ref _windowStartTicks, now.UtcTicks);
        }

        return Math.Max(0, _rate);
    }
}

/// <summary>Últimos erros (limitados) para exibir na tela.</summary>
internal sealed class RecentErrors(int capacity = 20)
{
    private readonly Queue<CodeControl.Contracts.MqttErrorEntry> _items = new();
    private readonly Lock _lock = new();

    public void Add(string message)
    {
        lock (_lock)
        {
            _items.Enqueue(new CodeControl.Contracts.MqttErrorEntry(DateTimeOffset.UtcNow, message));
            while (_items.Count > capacity)
            {
                _items.Dequeue();
            }
        }
    }

    public IReadOnlyList<CodeControl.Contracts.MqttErrorEntry> Snapshot()
    {
        lock (_lock)
        {
            return [.. _items.Reverse()];
        }
    }
}
