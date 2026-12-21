using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;
using FluentModbus;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using ModbusFunction = CodeControl.DataHub.Domain.Variables.ModbusFunction;
using ProtocolType = CodeControl.DataHub.Domain.Devices.ProtocolType;

namespace CodeControl.DataHub.Infrastructure.Tests.Modbus;

/// <summary>
/// Testes de integração contra um servidor Modbus TCP real (FluentModbus) rodando em processo, em porta livre.
/// </summary>
public sealed class ModbusTcpConnectorIntegrationTests : IDisposable
{
    private const byte UnitId = 1;
    private readonly ModbusTcpServer _server = new();
    private readonly int _port = FreePort();

    public ModbusTcpConnectorIntegrationTests()
    {
        _server.AddUnit(UnitId);
        _server.Start(new IPEndPoint(IPAddress.Loopback, _port));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task Read_MixedTypesAndFunctions_DecodesEverything()
    {
        var holding = _server.GetHoldingRegisterBuffer<byte>(UnitId);
        BinaryPrimitives.WriteInt16BigEndian(holding[(10 * 2)..], -200);          // reg 10 (start 10 + offset 0)
        BinaryPrimitives.WriteSingleBigEndian(holding[(12 * 2)..], 25.5f);        // reg 12-13
        "PUMP"u8.CopyTo(holding[(20 * 2)..]);                                     // reg 20-21
        BinaryPrimitives.WriteUInt16BigEndian(_server.GetInputRegisterBuffer<byte>(UnitId)[(15 * 2)..], 1234);
        _server.GetCoilBuffer<byte>(UnitId)[1] = 0b0000_0100;                    // coil 10 (start 10 + 0)

        var temp = Var("temp", DataType.Int16, 0);
        var flow = Var("flow", DataType.Float32, 2);
        var tag = Var("tag", DataType.String, 10, stringLength: 4);
        var input = Var("input", DataType.UInt16, 5, ModbusFunction.InputRegisters);
        var coil = Var("pump", DataType.Bool, 0, ModbusFunction.Coils);

        await using var connector = Connector([temp, flow, tag, input, coil], startAddress: 10);
        await connector.ConnectAsync(Ct);
        var readings = await connector.ReadAsync([temp, flow, tag, input, coil], Ct);

        readings.ShouldAllBe(r => r.Quality == Quality.Good);
        readings.Select(r => r.VariableId).ShouldBe([temp.Id, flow.Id, tag.Id, input.Id, coil.Id]);
        readings[0].Value.Number.ShouldBe(-200); // escala é aplicada depois, no DataHub
        readings[1].Value.Number.ShouldBe(25.5);
        readings[2].Value.Text.ShouldBe("PUMP");
        readings[3].Value.Number.ShouldBe(1234);
        readings[4].Value.Bool.ShouldBe(true);
    }

    [Fact]
    public async Task Write_HoldingRegisterAndCoil_ReachTheServer()
    {
        var setpoint = Var("setpoint", DataType.Float32, 0, scaling: Scaling.Create(0.5, 0).Value);
        var enable = Var("enable", DataType.Bool, 3, ModbusFunction.Coils);
        await using var connector = Connector([setpoint, enable]);
        await connector.ConnectAsync(Ct);

        var r1 = await connector.WriteAsync(setpoint, ReadingValue.FromNumber(50), Ct);
        var r2 = await connector.WriteAsync(enable, ReadingValue.FromBool(true), Ct);

        r1.IsSuccess.ShouldBeTrue();
        r2.IsSuccess.ShouldBeTrue();
        BinaryPrimitives.ReadSingleBigEndian(_server.GetHoldingRegisterBuffer<byte>(UnitId)).ShouldBe(100f); // 50 / 0.5
        ModbusValueCodec.DecodeBit(_server.GetCoilBuffer<byte>(UnitId), 3).ShouldBeTrue();
    }

    [Fact]
    public async Task Read_IllegalAddress_IsBadButConnectionStays()
    {
        var far = Var("far", DataType.UInt16, 0);
        var limitedServer = new ModbusTcpServer
        {
            // Simula um CLP que só tem registradores até 100.
            RequestValidator = (_, _, address, quantity) =>
                address + quantity > 100 ? ModbusExceptionCode.IllegalDataAddress : ModbusExceptionCode.OK,
        };
        var port = FreePort();
        limitedServer.AddUnit(UnitId);
        limitedServer.Start(new IPEndPoint(IPAddress.Loopback, port));
        try
        {
            await using var connector = Connector([far], startAddress: 5000, port: port);
            await connector.ConnectAsync(Ct);

            var reading = (await connector.ReadAsync([far], Ct)).ShouldHaveSingleItem();

            reading.Quality.ShouldBe(Quality.Bad);
            connector.Status.ShouldBe(ConnectorStatus.Connected);
        }
        finally
        {
            limitedServer.Dispose();
        }
    }

    [Fact]
    public async Task Read_ServerNeverAnswers_IsTimeoutAndDisconnects()
    {
        // Servidor TCP "mudo": aceita a conexão e nunca responde.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var v = Var("v", DataType.UInt16, 0);
        await using var connector = Connector([v], port: port, timeout: TimeSpan.FromMilliseconds(300));
        await connector.ConnectAsync(Ct);

        var reading = (await connector.ReadAsync([v], Ct)).ShouldHaveSingleItem();

        reading.Quality.ShouldBe(Quality.Timeout);
        connector.Status.ShouldBe(ConnectorStatus.Disconnected);
    }

    [Fact]
    public async Task Connect_NobodyListening_Throws()
    {
        var v = Var("v", DataType.UInt16, 0);
        await using var connector = Connector([v], port: FreePort(), timeout: TimeSpan.FromMilliseconds(500));

        await Should.ThrowAsync<Exception>(() => connector.ConnectAsync(Ct));
        connector.Status.ShouldBe(ConnectorStatus.Disconnected);
    }

    private ModbusTcpConnector Connector(
        IReadOnlyList<VariableSnapshot> variables, int startAddress = 0, int? port = null, TimeSpan? timeout = null)
    {
        var settings = ModbusTcpConnectionSettings.Create(
            "127.0.0.1", port ?? _port, UnitId, timeout ?? TimeSpan.FromSeconds(2), ModbusFunction.HoldingRegisters, startAddress).Value;
        var device = new DeviceSnapshot(DeviceId.New(), "CLP-teste", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1), settings, variables);
        return new ModbusTcpConnector(device, NullLogger<ModbusTcpConnector>.Instance);
    }

    private static VariableSnapshot Var(
        string name, DataType type, int offset, ModbusFunction function = ModbusFunction.HoldingRegisters,
        int? stringLength = null, Scaling? scaling = null) =>
        new(VariableId.New(), name, type, ModbusAddress.Create(offset, function, stringLength).Value,
            AccessMode.ReadWrite, scaling ?? Scaling.Identity);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
