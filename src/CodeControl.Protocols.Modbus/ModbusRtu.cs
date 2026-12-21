using System.Diagnostics;
using System.IO.Ports;
using CodeControl.Core.Modbus;

namespace CodeControl.Protocols.Modbus;

/// <summary>CRC-16/MODBUS (polinômio 0xA001 refletido, valor inicial 0xFFFF; byte menos significativo primeiro no quadro).</summary>
public static class ModbusCrc
{
    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
            }
        }

        return crc;
    }
}

/// <summary>Porta serial vista pelo driver. Abstração para testar o RTU sem hardware.</summary>
public interface ISerialChannel : IDisposable
{
    bool IsOpen { get; }

    void Open();

    void Close();

    void DiscardInput();

    void Write(byte[] buffer, int offset, int count);

    /// <summary>Lê exatamente <paramref name="count"/> bytes ou lança <see cref="TimeoutException"/>.</summary>
    void ReadExactly(byte[] buffer, int offset, int count, TimeSpan timeout);
}

/// <summary>Porta serial real (System.IO.Ports, da Microsoft, licença MIT).</summary>
public sealed class SystemSerialChannel(ModbusDeviceSettings settings) : ISerialChannel
{
    private readonly SerialPort _port = new(settings.PortName, settings.BaudRate, Map(settings.Parity), settings.DataBits, Map(settings.StopBits))
    {
        Handshake = Handshake.None,
    };

    public bool IsOpen => _port.IsOpen;

    public void Open() => _port.Open();

    public void Close() => _port.Close();

    public void DiscardInput()
    {
        if (_port.IsOpen)
        {
            _port.DiscardInBuffer();
        }
    }

    public void Write(byte[] buffer, int offset, int count) => _port.Write(buffer, offset, count);

    public void ReadExactly(byte[] buffer, int offset, int count, TimeSpan timeout)
    {
        // Leitura síncrona com ReadTimeout: é o modo confiável de cancelar uma leitura serial no Windows
        // (o ReadAsync da porta não interrompe a operação pendente, que "roubaria" a próxima resposta).
        _port.ReadTimeout = (int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
        var read = 0;
        while (read < count)
        {
            read += _port.Read(buffer, offset + read, count - read);
        }
    }

    public void Dispose() => _port.Dispose();

    private static Parity Map(SerialParity parity) => parity switch
    {
        SerialParity.Even => Parity.Even,
        SerialParity.Odd => Parity.Odd,
        _ => Parity.None,
    };

    private static StopBits Map(SerialStopBits stopBits) => stopBits == SerialStopBits.Two ? StopBits.Two : StopBits.One;
}

/// <summary>
/// Portas seriais compartilhadas: vários dispositivos RTU (escravos) na mesma porta usam <b>uma</b>
/// instância aberta e uma <b>fila única</b> (uma transação por vez no barramento RS-485).
/// </summary>
public sealed class SerialPortHub(Func<ModbusDeviceSettings, ISerialChannel> factory)
{
    private readonly Dictionary<string, SharedPort> _ports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public SerialPortHub()
        : this(settings => new SystemSerialChannel(settings))
    {
    }

    /// <summary>Quantas vezes cada porta está em uso (diagnóstico e testes).</summary>
    public int UsageCount(string portName)
    {
        lock (_gate)
        {
            return _ports.TryGetValue(portName, out var port) ? port.Users : 0;
        }
    }

    public SharedPort Acquire(ModbusDeviceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            if (_ports.TryGetValue(settings.PortName, out var existing))
            {
                if (!existing.SameLine(settings))
                {
                    throw new InvalidOperationException(
                        $"A porta {settings.PortName} já está em uso com outra configuração ({existing.Describe()}). Todos os escravos da mesma porta devem usar a mesma velocidade, paridade e bits.");
                }

                existing.Users++;
                return existing;
            }

            var port = new SharedPort(this, settings, factory(settings)) { Users = 1 };
            _ports[settings.PortName] = port;
            return port;
        }
    }

    internal void Release(SharedPort port)
    {
        lock (_gate)
        {
            if (--port.Users > 0)
            {
                return;
            }

            _ports.Remove(port.Name);
        }

        port.Channel.Dispose();
        port.Queue.Dispose();
    }

    public sealed class SharedPort
    {
        private readonly SerialPortHub _hub;
        private readonly ModbusDeviceSettings _settings;
        private long _lastFrameTicks;
        private int _released;

        internal SharedPort(SerialPortHub hub, ModbusDeviceSettings settings, ISerialChannel channel)
        {
            _hub = hub;
            _settings = settings;
            Channel = channel;
            Name = settings.PortName;

            // Silêncio mínimo entre quadros: 3,5 caracteres (11 bits cada); fixo em 1,75 ms acima de 19200 bps.
            InterFrameDelay = settings.BaudRate > 19_200 ? TimeSpan.FromMilliseconds(1.75) : TimeSpan.FromSeconds(3.5 * 11 / settings.BaudRate);
        }

        public string Name { get; }

        public ISerialChannel Channel { get; }

        /// <summary>Fila única da porta.</summary>
        public SemaphoreSlim Queue { get; } = new(1, 1);

        public TimeSpan InterFrameDelay { get; }

        internal int Users { get; set; }

        internal bool SameLine(ModbusDeviceSettings other) =>
            other.BaudRate == _settings.BaudRate && other.Parity == _settings.Parity &&
            other.DataBits == _settings.DataBits && other.StopBits == _settings.StopBits;

        internal string Describe() => $"{_settings.BaudRate} bps, {_settings.DataBits}{_settings.Parity.ToString()[0]}{(_settings.StopBits == SerialStopBits.One ? 1 : 2)}";

        /// <summary>Espera o silêncio entre quadros desde a última transação na porta.</summary>
        internal void WaitInterFrame()
        {
            var elapsed = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastFrameTicks));
            var remaining = InterFrameDelay - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                Thread.Sleep(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining);
            }
        }

        internal void MarkFrame() => Interlocked.Exchange(ref _lastFrameTicks, Stopwatch.GetTimestamp());

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _hub.Release(this);
            }
        }
    }
}

/// <summary>
/// Modbus RTU: endereço do escravo + PDU + CRC-16, numa porta serial compartilhada.
/// O fim da resposta é detectado pelo tamanho esperado para cada função (não depende de temporização
/// do Windows, que não garante os 3,5 caracteres de silêncio na leitura).
/// </summary>
public sealed class ModbusRtuTransport(SerialPortHub hub, ModbusDeviceSettings settings, TimeSpan timeout) : IModbusTransport
{
    private SerialPortHub.SharedPort? _port;

    public bool IsConnected => _port?.Channel.IsOpen == true;

    public async Task ConnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await DisconnectAsync().ConfigureAwait(false);
        var port = hub.Acquire(settings);
        await port.Queue.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!port.Channel.IsOpen)
            {
                port.Channel.Open();
            }
        }
        catch
        {
            port.Queue.Release();
            port.Release();
            throw;
        }

        port.Queue.Release();
        _port = port;
    }

    public Task DisconnectAsync()
    {
        Interlocked.Exchange(ref _port, null)?.Release();
        return Task.CompletedTask;
    }

    public async Task<byte[]> TransactAsync(byte unitId, byte[] pdu, Action<bool, ReadOnlyMemory<byte>>? frameLogger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pdu);
        var port = _port ?? throw new IOException("Porta serial não está aberta.");
        var frame = new byte[pdu.Length + 3];
        frame[0] = unitId;
        pdu.CopyTo(frame, 1);
        var crc = ModbusCrc.Compute(frame.AsSpan(0, frame.Length - 2));
        frame[^2] = (byte)(crc & 0xFF);
        frame[^1] = (byte)(crc >> 8);

        await port.Queue.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Bloqueante de propósito (ver SystemSerialChannel), fora da thread que chamou.
            return await Task.Run(() => Exchange(port, unitId, frame, frameLogger), ct).ConfigureAwait(false);
        }
        finally
        {
            port.Queue.Release();
        }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);

    /// <summary>Tamanho do restante da resposta, dado o código de função (e o byte de contagem, nas leituras).</summary>
    internal static int RemainingAfterFunction(byte function, Func<byte> readByteCount) => function switch
    {
        _ when (function & 0x80) != 0 => 1 + 2, // código de exceção + CRC
        0x01 or 0x02 or 0x03 or 0x04 => readByteCount() + 2,
        0x05 or 0x06 or 0x0F or 0x10 => 4 + 2,
        _ => throw new InvalidDataException($"Função {function:D2} inesperada na resposta RTU."),
    };

    private byte[] Exchange(SerialPortHub.SharedPort port, byte unitId, byte[] frame, Action<bool, ReadOnlyMemory<byte>>? frameLogger)
    {
        var channel = port.Channel;
        port.WaitInterFrame();
        channel.DiscardInput();
        frameLogger?.Invoke(true, frame);
        channel.Write(frame, 0, frame.Length);

        var buffer = new byte[256];
        try
        {
            channel.ReadExactly(buffer, 0, 2, timeout);
            var length = 2;
            var remaining = RemainingAfterFunction(buffer[1], () =>
            {
                channel.ReadExactly(buffer, 2, 1, timeout);
                length = 3;
                return buffer[2];
            });
            if (length + remaining > buffer.Length)
            {
                throw new InvalidDataException("Resposta RTU maior que o permitido (256 bytes).");
            }

            channel.ReadExactly(buffer, length, remaining, timeout);
            length += remaining;
            var response = buffer.AsSpan(0, length);
            frameLogger?.Invoke(false, response.ToArray());

            var expected = ModbusCrc.Compute(response[..^2]);
            if (response[^2] != (byte)(expected & 0xFF) || response[^1] != (byte)(expected >> 8))
            {
                throw new InvalidDataException("CRC inválido na resposta RTU (ruído na linha ou configuração serial diferente).");
            }

            if (response[0] != unitId)
            {
                throw new InvalidDataException($"Resposta do escravo {response[0]}, esperado {unitId}.");
            }

            return response[1..^2].ToArray();
        }
        finally
        {
            port.MarkFrame();
        }
    }
}
