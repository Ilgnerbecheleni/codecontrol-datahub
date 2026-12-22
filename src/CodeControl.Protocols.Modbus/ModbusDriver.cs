using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using Microsoft.Extensions.Logging;

namespace CodeControl.Protocols.Modbus;

public sealed class ModbusTcpDriverProvider(TimeProvider clock, ILoggerFactory loggers) : IProtocolDriverProvider
{
    public ProtocolType Protocol => ProtocolType.ModbusTcp;

    public IProtocolDriver Create(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var settings = ModbusDeviceSettings.Read(device.ConnectionSettingsJson);
        return new ModbusDriver(device, settings, new ModbusTcpTransport(settings.Host, settings.Port), clock, loggers.CreateLogger<ModbusDriver>());
    }
}

public sealed class ModbusRtuDriverProvider(SerialPortHub ports, TimeProvider clock, ILoggerFactory loggers) : IProtocolDriverProvider
{
    public ProtocolType Protocol => ProtocolType.ModbusRtu;

    public IProtocolDriver Create(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var settings = ModbusDeviceSettings.Read(device.ConnectionSettingsJson);
        var transport = new ModbusRtuTransport(ports, settings, TimeSpan.FromMilliseconds(device.TimeoutMs));
        return new ModbusDriver(device, settings, transport, clock, loggers.CreateLogger<ModbusDriver>());
    }
}

/// <summary>
/// Driver Modbus (TCP e RTU compartilham tudo, exceto o transporte). Agrupa as leituras, decodifica
/// os tipos e trata exceções do equipamento por variável. Timeout ou erro de E/S = perda de comunicação
/// (exceção para o motor reconectar).
/// </summary>
public sealed partial class ModbusDriver : IProtocolDriver, ITrafficReporter
{
    private readonly Device _device;
    private readonly ModbusDeviceSettings _settings;
    private readonly IModbusTransport _transport;
    private readonly TimeProvider _clock;
    private readonly ILogger<ModbusDriver> _logger;
    private readonly SemaphoreSlim _transaction = new(1, 1);
    private readonly ModbusTrafficCounters _traffic = new();
    private readonly HashSet<(ModbusArea Area, ushort Start, ushort Count)> _splitBlocks = [];
    private readonly Action<bool, ReadOnlyMemory<byte>>? _frameLogger;

    public ModbusDriver(Device device, ModbusDeviceSettings settings, IModbusTransport transport, TimeProvider clock, ILogger<ModbusDriver> logger)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _clock = clock;
        _logger = logger;
        if (settings.LogTraffic)
        {
            _frameLogger = (sent, frame) =>
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    var hex = Convert.ToHexString(frame.Span);
                    LogFrame(_logger, _device.Name, sent ? "TX" : "RX", hex);
                }
            };
        }
    }

    public bool IsConnected => _transport.IsConnected;

    /// <summary>O driver aplica o timeout do dispositivo a cada requisição (um ciclo pode ter várias).</summary>
    public bool HandlesRequestTimeouts => true;

    public DeviceTraffic Traffic => _traffic.Snapshot();

    public Task ConnectAsync(CancellationToken ct) => _transport.ConnectAsync(ct);

    public Task DisconnectAsync(CancellationToken ct) => _transport.DisconnectAsync();

    public async Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var results = new List<DriverReadResult>(variables.Count);
        var points = new List<ModbusPoint>(variables.Count);
        foreach (var variable in variables)
        {
            if (!ModbusAddress.TryParse(variable.Address, out var address, out var error))
            {
                results.Add(DriverReadResult.Failed(variable.Id, error, DataQuality.Bad));
                continue;
            }

            points.Add(new ModbusPoint(variable, address, address.RegisterCount(variable.DataType), address.ByteOrder ?? _settings.ByteOrder));
        }

        foreach (var block in ModbusReadPlanner.Plan(points, _settings.MaxRegistersPerRequest, _settings.MaxGap))
        {
            if (block.Points.Count > 1 && _splitBlocks.Contains((block.Area, block.Start, block.Count)))
            {
                foreach (var point in block.Points)
                {
                    await ReadBlockAsync(new ModbusReadBlock(block.Area, point.Address.Offset, (ushort)point.Count, [point]), results, ct).ConfigureAwait(false);
                }

                continue;
            }

            await ReadBlockAsync(block, results, ct).ConfigureAwait(false);
        }

        return results;
    }

    public async Task WriteAsync(Variable variable, VariableValue rawValue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (!ModbusAddress.TryParse(variable.Address, out var address, out var error))
        {
            throw new ArgumentException(error, nameof(variable));
        }

        byte[] request;
        if (address.Area == ModbusArea.Coil)
        {
            request = ModbusPdu.WriteSingleCoil(address.Offset, rawValue.AsDouble() is { } b && b != 0);
        }
        else if (address.Area == ModbusArea.HoldingRegister && address.Bit is null)
        {
            var registers = ModbusCodec.Encode(address, variable.DataType, rawValue, address.ByteOrder ?? _settings.ByteOrder);
            request = registers.Length == 1
                ? ModbusPdu.WriteSingleRegister(address.Offset, registers[0])
                : ModbusPdu.WriteMultipleRegisters(address.Offset, registers);
        }
        else
        {
            throw new NotSupportedException(address.Bit is null
                ? "Esta área Modbus é somente leitura."
                : "Escrita em um bit de registrador não é suportada: exigiria ler, alterar e regravar o registrador inteiro, sem garantia de atomicidade.");
        }

        var response = await TransactAsync(request, ct).ConfigureAwait(false);
        try
        {
            if (request[0] is (byte)ModbusFunction.WriteMultipleRegisters)
            {
                ModbusPdu.EnsureSuccess(request, response);
                if (response.Length < 5 || !response.AsSpan(1, 4).SequenceEqual(request.AsSpan(1, 4)))
                {
                    throw new InvalidDataException("A confirmação da escrita não corresponde ao pedido.");
                }
            }
            else
            {
                ModbusPdu.EnsureWriteEcho(request, response);
            }
        }
        catch (ModbusException ex)
        {
            _traffic.Exception(ex);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync().ConfigureAwait(false);
        _transaction.Dispose();
    }

    private async Task ReadBlockAsync(ModbusReadBlock block, List<DriverReadResult> results, CancellationToken ct)
    {
        var request = ModbusPdu.Read(ModbusPdu.ReadFunction(block.Area), block.Start, block.Count);
        byte[] response;
        try
        {
            response = await TransactAsync(request, ct).ConfigureAwait(false);
            ModbusPdu.EnsureSuccess(request, response);
        }
        catch (ModbusException ex)
        {
            _traffic.Exception(ex);
            if (block.Points.Count > 1 && ex.ExceptionCode is ModbusException.IllegalDataAddress or ModbusException.IllegalDataValue)
            {
                // O bloco cobre um endereço que o equipamento não tem (buraco no mapa): lê cada variável sozinha
                // e lembra disso para os próximos ciclos.
                LogBlockSplit(_logger, _device.Name, block.Area, block.Start, block.Count);
                _splitBlocks.Add((block.Area, block.Start, block.Count));
                foreach (var point in block.Points)
                {
                    await ReadBlockAsync(new ModbusReadBlock(block.Area, point.Address.Offset, (ushort)point.Count, [point]), results, ct).ConfigureAwait(false);
                }

                return;
            }

            foreach (var point in block.Points)
            {
                results.Add(DriverReadResult.Failed(point.Variable.Id, ex.Message));
            }

            return;
        }

        var now = _clock.GetUtcNow();
        if (block.Area is ModbusArea.Coil or ModbusArea.DiscreteInput)
        {
            var bits = ModbusPdu.ParseBits(request, response, block.Count);
            foreach (var point in block.Points)
            {
                results.Add(new DriverReadResult(point.Variable.Id, VariableValue.FromBoolean(bits[point.Address.Offset - block.Start]), DataQuality.Good, now));
            }

            return;
        }

        var registers = ModbusPdu.ParseRegisters(request, response, block.Count);
        foreach (var point in block.Points)
        {
            var slice = registers.AsSpan(point.Address.Offset - block.Start, point.Count);
            results.Add(new DriverReadResult(point.Variable.Id, ModbusCodec.Decode(point.Address, point.Variable.DataType, slice, point.ByteOrder), DataQuality.Good, now));
        }
    }

    private async Task<byte[]> TransactAsync(byte[] request, CancellationToken ct)
    {
        await _transaction.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(_device.TimeoutMs));
            _traffic.Sent(request.Length);
            byte[] response;
            try
            {
                response = await _transport.TransactAsync((byte)_settings.UnitId, request, _frameLogger, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _traffic.Timeout();
                throw new TimeoutException($"Sem resposta do escravo {_settings.UnitId} em {_device.TimeoutMs} ms.");
            }
            catch (TimeoutException)
            {
                _traffic.Timeout();
                throw new TimeoutException($"Sem resposta do escravo {_settings.UnitId} em {_device.TimeoutMs} ms.");
            }

            _traffic.Received(response.Length);
            return response;
        }
        finally
        {
            _transaction.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Modbus '{DeviceName}' {Direction} {Frame}")]
    private static partial void LogFrame(ILogger logger, string deviceName, string direction, string frame);

    [LoggerMessage(Level = LogLevel.Information, Message = "Modbus '{DeviceName}': o bloco {Area} {Start} (+{Count}) inclui endereços inexistentes; as variáveis passam a ser lidas individualmente.")]
    private static partial void LogBlockSplit(ILogger logger, string deviceName, ModbusArea area, ushort start, ushort count);
}
