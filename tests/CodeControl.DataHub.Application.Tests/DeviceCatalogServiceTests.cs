using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Devices;
using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Variables;
using NSubstitute;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests;

public class DeviceCatalogServiceTests
{
    private readonly InMemoryDeviceRepository _repository = new();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly DeviceCatalogService _sut;

    public DeviceCatalogServiceTests() => _sut = new DeviceCatalogService(_repository, _unitOfWork, Substitute.For<IDeviceChangeNotifier>());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Create_ValidDevice_IsSavedInactive()
    {
        var result = await _sut.CreateAsync(NewModbus("CLP-01"), Ct);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Status.ShouldBe(DeviceStatus.Inactive);
        _repository.All.ShouldHaveSingleItem();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_DuplicateNameIgnoringCase_IsConflictAndNotSaved()
    {
        await _sut.CreateAsync(NewModbus("CLP-01"), Ct);
        _unitOfWork.ClearReceivedCalls();

        var result = await _sut.CreateAsync(NewModbus("clp-01"), Ct);

        result.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.Conflict);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_RenameToOtherDevicesName_IsConflict()
    {
        await _sut.CreateAsync(NewModbus("A"), Ct);
        var b = (await _sut.CreateAsync(NewModbus("B"), Ct)).Value;

        var result = await _sut.UpdateAsync(b.Id, new UpdateDeviceCommand("a", "PLC", TimeSpan.FromSeconds(1)), Ct);

        result.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.Conflict);
    }

    [Fact]
    public async Task Update_KeepingOwnName_Succeeds()
    {
        var a = (await _sut.CreateAsync(NewModbus("A"), Ct)).Value;

        var result = await _sut.UpdateAsync(a.Id, new UpdateDeviceCommand("A", "Inversor", TimeSpan.FromSeconds(2)), Ct);

        result.Value.Type.ShouldBe("Inversor");
    }

    [Fact]
    public async Task Get_Unknown_IsNotFound()
    {
        var result = await _sut.GetAsync(Guid.NewGuid(), Ct);

        result.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.NotFound);
    }

    [Fact]
    public async Task FullFlow_ConfigureAddVariableActivate()
    {
        var device = (await _sut.CreateAsync(NewModbus("CLP-01"), Ct)).Value;

        var connection = await _sut.ConfigureConnectionAsync(
            device.Id, new ConnectionDto(Modbus: new ModbusConnectionDto("10.0.0.5", UnitId: 3)), Ct);
        var variable = await _sut.AddVariableAsync(device.Id, new VariableCommand(
            "Temperatura", "°C", DataType.Int16, Modbus: new ModbusAddressDto(10), ScaleFactor: 0.1), Ct);
        var activated = await _sut.ActivateAsync(device.Id, Ct);

        connection.IsSuccess.ShouldBeTrue();
        variable.Value.ScaleFactor.ShouldBe(0.1);
        activated.Value.Status.ShouldBe(DeviceStatus.Active);
        activated.Value.Connection!.Modbus!.UnitId.ShouldBe(3);
    }

    [Fact]
    public async Task AddVariable_MqttAddressOnModbusDevice_IsValidation()
    {
        var device = (await _sut.CreateAsync(NewModbus("CLP-01"), Ct)).Value;

        var result = await _sut.AddVariableAsync(device.Id, new VariableCommand(
            "Temp", null, DataType.Float32, Mqtt: new MqttAddressDto("a/b")), Ct);

        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("variable.address");
    }

    [Fact]
    public async Task AddVariable_InvalidScaleAndAddress_ReportsBoth()
    {
        var device = (await _sut.CreateAsync(NewModbus("CLP-01"), Ct)).Value;

        var result = await _sut.AddVariableAsync(device.Id, new VariableCommand(
            "Temp", null, DataType.Float32, Modbus: new ModbusAddressDto(-1), ScaleFactor: 0), Ct);

        result.Errors.Select(e => e.Code).ShouldBe(["modbus.offset", "scaling.factor"], ignoreOrder: true);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>()); // só o Create
    }

    [Fact]
    public async Task ConfigureConnection_MqttWithCredentialRef_StoresOnlySecretName()
    {
        var device = (await _sut.CreateAsync(
            new CreateDeviceCommand("Sensor", "IoT", ProtocolType.Mqtt, TimeSpan.FromSeconds(5)), Ct)).Value;

        var result = await _sut.ConfigureConnectionAsync(device.Id, new ConnectionDto(Mqtt: new MqttConnectionDto(
            "broker.local", Credentials: new CredentialDto("datahub", "MQTT_PASSWORD"))), Ct);

        result.Value.Connection!.Mqtt!.Credentials!.PasswordSecretName.ShouldBe("MQTT_PASSWORD");
    }

    [Fact]
    public async Task Delete_ActiveDevice_IsConflict()
    {
        var device = await CreateActiveDeviceAsync();

        var result = await _sut.DeleteAsync(device.Id, Ct);

        result.Errors.ShouldHaveSingleItem().Kind.ShouldBe(ErrorKind.Conflict);
        _repository.All.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Delete_InactiveDevice_Removes()
    {
        var device = await CreateActiveDeviceAsync();
        await _sut.DeactivateAsync(device.Id, Ct);

        var result = await _sut.DeleteAsync(device.Id, Ct);

        result.IsSuccess.ShouldBeTrue();
        _repository.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task UpdateAndRemoveVariable_Work()
    {
        var device = (await _sut.CreateAsync(NewModbus("CLP-01"), Ct)).Value;
        var variable = (await _sut.AddVariableAsync(device.Id, Var("Pressao", 0), Ct)).Value;

        var updated = await _sut.UpdateVariableAsync(device.Id, variable.Id, Var("Pressao", 4), Ct);
        var removed = await _sut.RemoveVariableAsync(device.Id, variable.Id, Ct);

        updated.Value.Modbus!.Offset.ShouldBe(4);
        removed.IsSuccess.ShouldBeTrue();
        (await _sut.GetAsync(device.Id, Ct)).Value.Variables.ShouldBeEmpty();
    }

    private static CreateDeviceCommand NewModbus(string name) =>
        new(name, "PLC", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1));

    private static VariableCommand Var(string name, int offset) =>
        new(name, "bar", DataType.Float32, Modbus: new ModbusAddressDto(offset));

    private async Task<DeviceDto> CreateActiveDeviceAsync()
    {
        var device = (await _sut.CreateAsync(NewModbus("CLP-01"), Ct)).Value;
        await _sut.ConfigureConnectionAsync(device.Id, new ConnectionDto(Modbus: new ModbusConnectionDto("10.0.0.5")), Ct);
        await _sut.AddVariableAsync(device.Id, Var("Pressao", 0), Ct);
        return (await _sut.ActivateAsync(device.Id, Ct)).Value;
    }
}
