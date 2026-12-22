namespace CodeControl.Runtime.Buffering;

/// <summary>Item pendente no buffer offline. <see cref="RecordId"/> é único por destino e torna o reenvio idempotente.</summary>
public sealed record BufferedItem(long Sequence, string Destination, string TargetKey, Guid RecordId, DateTimeOffset Timestamp, string Payload);

public sealed record BufferEntry(string TargetKey, Guid RecordId, DateTimeOffset Timestamp, string Payload);

/// <summary>Política de capacidade aplicada ao enfileirar num destino.</summary>
public sealed record BufferLimits(long MaxRecords, bool DiscardOldest);

/// <param name="Accepted">Itens gravados no buffer.</param>
/// <param name="Discarded">Itens perdidos por capacidade (os mais antigos ou os novos, conforme a política). Nunca silencioso: o chamador registra.</param>
public sealed record BufferEnqueueResult(int Accepted, long Discarded);

/// <summary>
/// Buffer offline persistente (store and forward, seção 19), compartilhado por bancos externos e republicação MQTT.
/// Um item só sai do buffer com <see cref="Remove"/>, chamado depois da confirmação do destino.
/// Implementação: buffer.db (SQLite), separado do histórico e das configurações.
/// </summary>
public interface IOfflineBuffer
{
    BufferEnqueueResult Enqueue(string destination, IReadOnlyList<BufferEntry> entries, BufferLimits limits);

    IReadOnlyList<BufferedItem> Peek(string destination, int max, string? targetKey = null);

    IReadOnlyList<string> TargetKeys(string destination);

    void Remove(string destination, IReadOnlyList<long> sequences);

    long Count(string destination);

    /// <summary>Remove itens mais antigos que <paramref name="olderThan"/>; devolve quantos (contados como descartados).</summary>
    long Expire(string destination, DateTimeOffset olderThan);

    long Discarded(string destination);
}
