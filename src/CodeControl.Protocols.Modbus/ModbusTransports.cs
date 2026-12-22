using System.Buffers.Binary;
using System.Net.Sockets;
using CodeControl.Contracts;

namespace CodeControl.Protocols.Modbus;

/// <summary>Contadores de tráfego de um dispositivo (diagnóstico). Seguros para várias threads.</summary>
public sealed class ModbusTrafficCounters
{
    private long _requests;
    private long _responses;
    private long _timeouts;
    private long _exceptions;
    private long _bytesSent;
    private long _bytesReceived;
    private string? _lastException;

    public void Sent(int bytes)
    {
        Interlocked.Increment(ref _requests);
        Interlocked.Add(ref _bytesSent, bytes);
    }

    public void Received(int bytes)
    {
        Interlocked.Increment(ref _responses);
        Interlocked.Add(ref _bytesReceived, bytes);
    }

    public void Timeout() => Interlocked.Increment(ref _timeouts);

    public void Exception(ModbusException exception)
    {
        Interlocked.Increment(ref _exceptions);
        Volatile.Write(ref _lastException, exception.Message);
    }

    public DeviceTraffic Snapshot() => new(
        Interlocked.Read(ref _requests),
        Interlocked.Read(ref _responses),
        Interlocked.Read(ref _timeouts),
        Interlocked.Read(ref _exceptions),
        Interlocked.Read(ref _bytesSent),
        Interlocked.Read(ref _bytesReceived),
        Volatile.Read(ref _lastException));
}

/// <summary>Canal que entrega uma PDU ao escravo e devolve a PDU de resposta (TCP ou RTU).</summary>
public interface IModbusTransport : IAsyncDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken ct);

    Task DisconnectAsync();

    /// <param name="frameLogger">Recebe cada quadro bruto (enviado = true), para o log de tráfego.</param>
    Task<byte[]> TransactAsync(byte unitId, byte[] pdu, Action<bool, ReadOnlyMemory<byte>>? frameLogger, CancellationToken ct);
}

/// <summary>
/// Modbus TCP: cabeçalho MBAP (transação, protocolo 0, tamanho, unit id) + PDU, sobre um socket TCP.
/// Uma transação por vez (o driver serializa); respostas com id de transação antigo são descartadas.
/// </summary>
public sealed class ModbusTcpTransport(string host, int port) : IModbusTransport
{
    private const int MaxPduLength = 253;

    private TcpClient? _client;
    private NetworkStream? _stream;
    private ushort _transactionId;

    public bool IsConnected => _client?.Connected == true && _stream is not null;

    public async Task ConnectAsync(CancellationToken ct)
    {
        await DisconnectAsync().ConfigureAwait(false);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        _client = client;
        _stream = client.GetStream();
    }

    public Task DisconnectAsync()
    {
        _stream?.Dispose();
        _client?.Dispose();
        _stream = null;
        _client = null;
        return Task.CompletedTask;
    }

    public async Task<byte[]> TransactAsync(byte unitId, byte[] pdu, Action<bool, ReadOnlyMemory<byte>>? frameLogger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pdu);
        var stream = _stream ?? throw new IOException("Conexão TCP não está aberta.");
        var id = unchecked(++_transactionId);
        var frame = new byte[7 + pdu.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, id);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(pdu.Length + 1));
        frame[6] = unitId;
        pdu.CopyTo(frame, 7);
        frameLogger?.Invoke(true, frame);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);

        var header = new byte[7];
        while (true)
        {
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) != 0 || length is < 2 or > MaxPduLength + 1)
            {
                throw new InvalidDataException("Cabeçalho Modbus TCP inválido na resposta.");
            }

            var body = new byte[length - 1];
            await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            frameLogger?.Invoke(false, Concat(header, body));
            if (BinaryPrimitives.ReadUInt16BigEndian(header) == id)
            {
                return body;
            }

            // Resposta atrasada de um pedido anterior (que expirou): descarta e espera a certa.
        }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var all = new byte[a.Length + b.Length];
        a.CopyTo(all, 0);
        b.CopyTo(all, a.Length);
        return all;
    }
}
