using System.Text;
using CodeControl.Contracts;

namespace CodeControl.Protocols.Mqtt;

/// <summary>
/// Memória do MQTT Explorer para uma fonte (broker interno ou conexão externa): último estado de cada tópico
/// e um histórico curto. Tudo limitado — quantidade de tópicos, mensagens por tópico e tamanho de payload —
/// para que um broker movimentado não consuma memória sem limite.
/// </summary>
internal sealed class MqttTopicStore(int maxTopics = 5000, int historyPerTopic = 20, int maxPayloadChars = 64 * 1024)
{
    private readonly Dictionary<string, TopicState> _topics = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private long _totalMessages;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _topics.Count;
            }
        }
    }

    public long TotalMessages => Interlocked.Read(ref _totalMessages);

    public void Record(MqttInboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var entry = ToExplorerMessage(message);
        Interlocked.Increment(ref _totalMessages);
        lock (_lock)
        {
            if (!_topics.TryGetValue(message.Topic, out var state))
            {
                if (_topics.Count >= maxTopics)
                {
                    // Descarta o tópico há mais tempo sem mensagem.
                    var oldest = _topics.MinBy(t => t.Value.Last.ReceivedAt).Key;
                    _topics.Remove(oldest);
                }

                state = new TopicState();
                _topics[message.Topic] = state;
            }

            state.Count++;
            state.Last = entry;
            state.History.Enqueue(entry);
            while (state.History.Count > historyPerTopic)
            {
                state.History.Dequeue();
            }
        }
    }

    public IReadOnlyList<MqttExplorerTopic> Topics(string? search, int max)
    {
        lock (_lock)
        {
            IEnumerable<KeyValuePair<string, TopicState>> query = _topics;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(t => t.Key.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                                         t.Value.Last.Payload.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            return query
                .OrderBy(t => t.Key, StringComparer.Ordinal)
                .Take(max)
                .Select(t => new MqttExplorerTopic(
                    t.Key, t.Value.Count, t.Value.Last.ReceivedAt, t.Value.Last.Size, t.Value.Last.Qos, t.Value.Last.Retain,
                    Preview(t.Value.Last)))
                .ToList();
        }
    }

    public IReadOnlyList<MqttExplorerMessage> History(string topic)
    {
        lock (_lock)
        {
            return _topics.TryGetValue(topic, out var state) ? [.. state.History.Reverse()] : [];
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _topics.Clear();
        }
    }

    private MqttExplorerMessage ToExplorerMessage(MqttInboundMessage message)
    {
        string text;
        var binary = false;
        try
        {
            text = new UTF8Encoding(false, true).GetString(message.Payload);
        }
        catch (DecoderFallbackException)
        {
            binary = true;
            text = Convert.ToHexString(message.Payload.AsSpan(0, Math.Min(message.Payload.Length, maxPayloadChars / 2)));
        }

        var truncated = text.Length > maxPayloadChars;
        if (truncated)
        {
            text = text[..maxPayloadChars];
        }

        return new MqttExplorerMessage(message.Topic, text, binary, truncated, message.Payload.Length, message.Qos, message.Retain, message.ReceivedAt, message.Origin ?? message.ClientId);
    }

    private static string Preview(MqttExplorerMessage message)
    {
        var text = message.IsBinary ? $"[binário, {message.Size} bytes]" : message.Payload.ReplaceLineEndings(" ");
        return text.Length <= 120 ? text : text[..120] + "…";
    }

    private sealed class TopicState
    {
        public long Count { get; set; }

        public MqttExplorerMessage Last { get; set; } = null!;

        public Queue<MqttExplorerMessage> History { get; } = new();
    }
}
