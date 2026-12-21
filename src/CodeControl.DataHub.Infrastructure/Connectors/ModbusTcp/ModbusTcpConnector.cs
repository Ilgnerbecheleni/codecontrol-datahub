using System.Net;
using System.Net.Sockets;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using FluentModbus;
using Microsoft.Extensions.Logging;
using ModbusFunction = CodeControl.DataHub.Domain.Variables.ModbusFunction;

namespace CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;

/// <summary>
/// Conector Modbus TCP sobre FluentModbus. Uma instância (e um socket) por device.
/// Leituras e escritas são serializadas, porque o Modbus TCP aqui é um request/response por vez.
/// </summary>
public sealed partial class ModbusTcpConnector : IDeviceConnector
{
    private const int SocketTimeoutMarginMs = 500;
    private readonly DeviceSnapshot _device;
    private readonly ModbusTcpConnectionSettings _settings;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _io = new(1, 1);
    private ModbusTcpClient? _client;
    private volatile ConnectorStatus _status = ConnectorStatus.Disconnected;

    public ModbusTcpConnector(DeviceSnapshot device, ILogger<ModbusTcpConnector> logger)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
        _settings = device.Connection as ModbusTcpConnectionSettings
            ?? throw new ArgumentException("O device não tem conexão Modbus TCP.", nameof(device));
        _logger = logger;
    }

    public ConnectorStatus Status => _status;

    private int TimeoutMs => (int)_settings.Timeout.TotalMilliseconds;

    public async Task ConnectAsync(CancellationToken ct)
    {
        _status = ConnectorStatus.Connecting;
        try
        {
            var endpoint = await ResolveAsync(ct);
            var client = new ModbusTcpClient
            {
                // O timeout que vale é o nosso (WaitAsync). O do socket fica um pouco maior,
                // só como rede de segurança, para a falha sempre chegar como Timeout de forma previsível.
                ConnectTimeout = TimeoutMs,
                ReadTimeout = TimeoutMs + SocketTimeoutMarginMs,
                WriteTimeout = TimeoutMs + SocketTimeoutMarginMs,
            };

            // FluentModbus só tem Connect síncrono: rodamos fora da thread chamadora, com timeout e cancelamento.
            await Task.Run(() => client.Connect(endpoint, ModbusEndianness.BigEndian), ct)
                .WaitAsync(_settings.Timeout, ct);

            _client = client;
            _status = ConnectorStatus.Connected;
        }
        catch
        {
            _status = ConnectorStatus.Disconnected;
            throw;
        }
    }

    public Task DisconnectAsync(CancellationToken ct)
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
        {
            client.Disconnect();
            client.Dispose();
        }

        _status = ConnectorStatus.Disconnected;
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<RawReading>> ReadAsync(IReadOnlyList<VariableSnapshot> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var results = new Dictionary<VariableId, RawReading>(variables.Count);
        var items = variables.Select(ToItem).ToList();

        await _io.WaitAsync(ct);
        try
        {
            foreach (var block in ModbusReadPlanner.Plan(items))
            {
                foreach (var reading in await ReadBlockAsync(block, ct))
                {
                    results[reading.VariableId] = reading;
                }
            }
        }
        finally
        {
            _io.Release();
        }

        return [.. variables.Select(v => results[v.Id])];
    }

    public async Task<Result> WriteAsync(VariableSnapshot variable, ReadingValue value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variable);
        var item = ToItem(variable);
        if (!item.Function.IsWritable())
        {
            return Error.Validation("write.function", $"{item.Function} não aceita escrita.");
        }

        await _io.WaitAsync(ct);
        try
        {
            var client = _client ?? throw new InvalidOperationException("Não conectado.");
            if (item.Function == ModbusFunction.Coils)
            {
                if (value.Kind != ValueKind.Bool)
                {
                    return Error.Validation("write.value", $"A variável '{variable.Name}' espera um valor booleano.");
                }

                await client.WriteSingleCoilAsync(_settings.UnitId, item.Address, value.Bool!.Value, ct).WaitAsync(_settings.Timeout, ct);
                return Result.Success();
            }

            var encoded = ModbusValueCodec.EncodeRegisters(value, variable);
            if (encoded.IsFailure)
            {
                return encoded;
            }

            var address = (ushort)item.Address;
            var write = encoded.Value.Length == 2
                ? client.WriteSingleRegisterAsync(_settings.UnitId, address, encoded.Value, ct)
                : client.WriteMultipleRegistersAsync(_settings.UnitId, address, encoded.Value, ct);
            await write.WaitAsync(_settings.Timeout, ct);
            return Result.Success();
        }
        catch (ModbusException ex)
        {
            return Error.Validation("write.rejected", $"O device recusou a escrita: {ex.ExceptionCode}.");
        }
        catch (Exception ex) when (IsConnectionFailure(ex) && !ct.IsCancellationRequested)
        {
            _status = ConnectorStatus.Disconnected;
            return Error.Conflict("write.failed", $"Falha de comunicação na escrita: {ex.Message}");
        }
        finally
        {
            _io.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync(CancellationToken.None);
        _io.Dispose();
    }

    private async Task<IEnumerable<RawReading>> ReadBlockAsync(ModbusReadBlock block, CancellationToken ct)
    {
        var client = _client;
        if (client is null || _status != ConnectorStatus.Connected)
        {
            return block.Items.Select(i => RawReading.Failed(i.Variable.Id, Quality.Bad));
        }

        try
        {
            var data = await ReadRawAsync(client, block, ct).WaitAsync(_settings.Timeout, ct);
            return block.Items.Select(i => Decode(i, block, data.Span));
        }
        catch (ModbusException ex)
        {
            // O device respondeu com erro (ex.: endereço ilegal). A conexão continua válida.
            LogDeviceException(_device.Name, block.Function, block.Start, block.Count, ex.ExceptionCode);
            return block.Items.Select(i => RawReading.Failed(i.Variable.Id, Quality.Bad));
        }
        catch (Exception ex) when (IsConnectionFailure(ex) && !ct.IsCancellationRequested)
        {
            // Timeout ou socket quebrado: o fluxo de request/response pode estar dessincronizado.
            // Marcamos como desconectado para o worker reconectar.
            var quality = IsTimeout(ex) ? Quality.Timeout : Quality.Bad;
            LogReadFailed(ex, _device.Name, quality);
            _status = ConnectorStatus.Disconnected;
            return block.Items.Select(i => RawReading.Failed(i.Variable.Id, quality));
        }
    }

    private async Task<Memory<byte>> ReadRawAsync(ModbusTcpClient client, ModbusReadBlock block, CancellationToken ct)
    {
        var start = (ushort)block.Start;
        var count = (ushort)block.Count;
        var unit = _settings.UnitId;
        return block.Function switch
        {
            ModbusFunction.HoldingRegisters => await client.ReadHoldingRegistersAsync(unit, start, count, ct),
            ModbusFunction.InputRegisters => await client.ReadInputRegistersAsync(unit, start, count, ct),
            ModbusFunction.Coils => await client.ReadCoilsAsync(unit, start, count, ct),
            ModbusFunction.DiscreteInputs => await client.ReadDiscreteInputsAsync(unit, start, count, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(block), block.Function, null),
        };
    }

    private static RawReading Decode(ModbusReadItem item, ModbusReadBlock block, ReadOnlySpan<byte> data)
    {
        var offset = item.Address - block.Start;
        var variable = item.Variable;
        if (item.Function.IsBitFunction())
        {
            return new RawReading(variable.Id, ReadingValue.FromBool(ModbusValueCodec.DecodeBit(data, offset)), Quality.Good);
        }

        var address = (ModbusAddress)variable.Address;
        var value = ModbusValueCodec.DecodeRegisters(
            data.Slice(offset * 2, item.Count * 2), variable.DataType, address.WordOrder, address.StringLength);

        // Float NaN/Infinito no registrador indica valor inválido no device.
        var quality = value.Kind == ValueKind.Number && !double.IsFinite(value.Number!.Value) ? Quality.Bad : Quality.Good;
        return new RawReading(variable.Id, value, quality);
    }

    private ModbusReadItem ToItem(VariableSnapshot variable)
    {
        var address = (ModbusAddress)variable.Address;
        var function = address.Function ?? _settings.DefaultFunction;
        var count = function.IsBitFunction() ? 1 : variable.DataType.RegisterCount(address.StringLength);
        return new ModbusReadItem(variable, function, _settings.StartAddress + address.Offset, count);
    }

    private async Task<IPEndPoint> ResolveAsync(CancellationToken ct)
    {
        if (IPAddress.TryParse(_settings.Host, out var ip))
        {
            return new IPEndPoint(ip, _settings.Port);
        }

        var addresses = await Dns.GetHostAddressesAsync(_settings.Host, ct);
        var chosen = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
        return new IPEndPoint(chosen, _settings.Port);
    }

    private static bool IsTimeout(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConnectionFailure(Exception ex) =>
        ex is TimeoutException or IOException or SocketException or ObjectDisposedException or InvalidOperationException
            or OperationCanceledException;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Device {Device} respondeu exceção Modbus {Code} em {Function} {Start}+{Count}")]
    private partial void LogDeviceException(string device, ModbusFunction function, int start, int count, ModbusExceptionCode code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Leitura do device {Device} falhou ({Quality}); será reconectado")]
    private partial void LogReadFailed(Exception ex, string device, Quality quality);
}
