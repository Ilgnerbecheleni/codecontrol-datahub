using System.Collections.Concurrent;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Tests.Acquisition;

internal sealed class FakeConnector : IDeviceConnector
{
    private int _connectCalls;
    private int _readCalls;

    /// <summary>Recebe o número da chamada (1, 2, ...) e devolve a exceção a lançar, ou null.</summary>
    public Func<int, Exception?> OnConnect { get; set; } = _ => null;

    public Func<int, Exception?> OnRead { get; set; } = _ => null;

    public int ConnectCalls => _connectCalls;

    public int ReadCalls => _readCalls;

    public bool Disposed { get; private set; }

    public List<(VariableSnapshot Variable, ReadingValue Value)> Writes { get; } = [];

    public ConnectorStatus Status { get; set; } = ConnectorStatus.Disconnected;

    public Task ConnectAsync(CancellationToken ct)
    {
        var error = OnConnect(Interlocked.Increment(ref _connectCalls));
        if (error is not null)
        {
            throw error;
        }

        Status = ConnectorStatus.Connected;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken ct)
    {
        Status = ConnectorStatus.Disconnected;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RawReading>> ReadAsync(IReadOnlyList<VariableSnapshot> variables, CancellationToken ct)
    {
        var error = OnRead(Interlocked.Increment(ref _readCalls));
        if (error is not null)
        {
            throw error;
        }

        return Task.FromResult<IReadOnlyList<RawReading>>(
            [.. variables.Select(v => new RawReading(v.Id, ReadingValue.FromNumber(ReadCalls), Quality.Good))]);
    }

    public Task<Result> WriteAsync(VariableSnapshot variable, ReadingValue value, CancellationToken ct)
    {
        Writes.Add((variable, value));
        return Task.FromResult(Result.Success());
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeConnectorFactory : IDeviceConnectorFactory
{
    private readonly ConcurrentDictionary<DeviceId, ConcurrentQueue<FakeConnector>> _created = new();

    public Action<DeviceId, FakeConnector> Configure { get; set; } = (_, _) => { };

    public bool Supports(ProtocolType protocol) => protocol == ProtocolType.ModbusTcp;

    public IDeviceConnector Create(DeviceSnapshot device)
    {
        if (!Supports(device.Protocol))
        {
            throw new NotSupportedException($"Protocolo {device.Protocol} sem conector.");
        }

        var connector = new FakeConnector();
        Configure(device.Id, connector);
        _created.GetOrAdd(device.Id, _ => new()).Enqueue(connector);
        return connector;
    }

    public IReadOnlyList<FakeConnector> CreatedFor(DeviceId id) =>
        _created.TryGetValue(id, out var list) ? [.. list] : [];
}

internal sealed class RecordingIngestor : IReadingIngestor
{
    public ConcurrentQueue<(DeviceId Device, RawReading Reading)> Received { get; } = new();

    public Func<Exception?> OnIngest { get; set; } = () => null;

    public IReadOnlyList<RawReading> For(DeviceId id) => [.. Received.Where(r => r.Device == id).Select(r => r.Reading)];

    public ValueTask IngestAsync(DeviceSnapshot device, IReadOnlyList<RawReading> readings, CancellationToken ct)
    {
        foreach (var r in readings)
        {
            Received.Enqueue((device.Id, r));
        }

        var error = OnIngest();
        return error is null ? ValueTask.CompletedTask : ValueTask.FromException(error);
    }
}

internal static class Snapshots
{
    public static DeviceSnapshot Modbus(string name = "CLP", TimeSpan? interval = null, int variables = 2, ProtocolType protocol = ProtocolType.ModbusTcp)
    {
        ConnectionSettings connection = protocol == ProtocolType.ModbusTcp
            ? ModbusTcpConnectionSettings.Create("10.0.0.1").Value
            : MqttConnectionSettings.Create("broker").Value;
        VariableAddress address = protocol == ProtocolType.ModbusTcp
            ? ModbusAddress.Create(0, ModbusFunction.HoldingRegisters).Value
            : MqttTopicAddress.Create("a/b").Value;

        return new DeviceSnapshot(
            DeviceId.New(), name, protocol, interval ?? TimeSpan.FromSeconds(1), connection,
            [.. Enumerable.Range(0, variables).Select(i => new VariableSnapshot(
                VariableId.New(), $"v{i}", DataType.UInt16, address, AccessMode.ReadWrite, Scaling.Identity))]);
    }
}

internal static class Eventually
{
    /// <summary>Espera uma condição ficar verdadeira (os workers rodam em outra thread).</summary>
    public static async Task True(Func<bool> condition, string because = "", int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Condição não satisfeita: {because}");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Avança o relógio falso em passos até a condição valer. Evita corrida entre o teste
    /// avançar o tempo e o worker registrar o próximo timer.
    /// </summary>
    public static async Task AdvanceUntil(
        Microsoft.Extensions.Time.Testing.FakeTimeProvider time, TimeSpan step, Func<bool> condition, string because = "")
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Condição não satisfeita: {because}");
            }

            time.Advance(step);
            await Task.Delay(5);
        }
    }
}
