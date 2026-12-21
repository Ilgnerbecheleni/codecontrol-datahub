using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Devices;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;
using CodeControl.DataHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeControl.DataHub.Infrastructure.Tests.Persistence;

/// <summary>
/// Mesma bateria de testes para os dois providers: garante que trocar SQLite por Postgres
/// (só por configuração) não muda o comportamento.
/// </summary>
public abstract class RepositoryTests(IDatabaseFixture fixture)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Device_RoundTripsWithVariablesConnectionAndMetadata()
    {
        var db = await fixture.CreateDatabaseAsync();
        var device = NewDevice("CLP-01");
        device.UpdateDetails("CLP-01", "PLC", TimeSpan.FromMilliseconds(1500), new Dictionary<string, string> { ["linha"] = "3" });
        device.AddVariable(new VariableDefinition("Temp", "°C", DataType.Int16,
            ModbusAddress.Create(4, ModbusFunction.InputRegisters).Value, AccessMode.Read, Scaling.Create(0.1, -40).Value));
        device.Activate();
        await SaveAsync(db, device);

        await using var context = db.CreateDbContext();
        var loaded = (await new EfDeviceRepository(context).GetAsync(device.Id, Ct))!;

        loaded.Name.ShouldBe("CLP-01");
        loaded.Status.ShouldBe(DeviceStatus.Active);
        loaded.ReadInterval.ShouldBe(TimeSpan.FromMilliseconds(1500));
        loaded.Metadata["LINHA"].ShouldBe("3");
        loaded.Connection.ShouldBe(device.Connection);
        var variable = loaded.Variables.ShouldHaveSingleItem();
        variable.Address.ShouldBe(ModbusAddress.Create(4, ModbusFunction.InputRegisters).Value);
        variable.Scaling.ShouldBe(Scaling.Create(0.1, -40).Value);
        variable.Unit.ShouldBe("°C");
    }

    [Fact]
    public async Task NameExists_IgnoresCase_AndCanExcludeSelf()
    {
        var db = await fixture.CreateDatabaseAsync();
        var device = NewDevice("Caldeira");
        await SaveAsync(db, device);

        await using var context = db.CreateDbContext();
        var repository = new EfDeviceRepository(context);

        (await repository.NameExistsAsync("CALDEIRA", null, Ct)).ShouldBeTrue();
        (await repository.NameExistsAsync("caldeira", device.Id, Ct)).ShouldBeFalse();
        (await repository.NameExistsAsync("Outra", null, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task UniqueIndex_RejectsDuplicateNameEvenIfApplicationCheckIsBypassed()
    {
        var db = await fixture.CreateDatabaseAsync();
        await SaveAsync(db, NewDevice("Bomba"));

        await Should.ThrowAsync<DbUpdateException>(() => SaveAsync(db, NewDevice("BOMBA")));
    }

    [Fact]
    public async Task UpdateAndRemoveVariable_ArePersisted_AndDeleteCascades()
    {
        var db = await fixture.CreateDatabaseAsync();
        var device = NewDevice("CLP-02");
        var v1 = device.AddVariable(Var("a", 0)).Value;
        var v2 = device.AddVariable(Var("b", 1)).Value;
        await SaveAsync(db, device);

        await using (var context = db.CreateDbContext())
        {
            var repository = new EfDeviceRepository(context);
            var loaded = (await repository.GetAsync(device.Id, Ct))!;
            loaded.UpdateVariable(v1.Id, Var("a2", 10)).IsSuccess.ShouldBeTrue();
            loaded.RemoveVariable(v2.Id).IsSuccess.ShouldBeTrue();
            await repository.SaveChangesAsync(Ct);
        }

        await using (var context = db.CreateDbContext())
        {
            var repository = new EfDeviceRepository(context);
            var loaded = (await repository.GetAsync(device.Id, Ct))!;
            loaded.Variables.ShouldHaveSingleItem().Name.ShouldBe("a2");

            repository.Remove(loaded);
            await repository.SaveChangesAsync(Ct);
        }

        await using (var context = db.CreateDbContext())
        {
            (await context.Devices.CountAsync(Ct)).ShouldBe(0);
            (await context.Set<Variable>().CountAsync(Ct)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Readings_BatchInsertAndQueryByPeriod()
    {
        var db = await fixture.CreateDatabaseAsync();
        var repository = new EfReadingRepository(db);
        var device = DeviceId.New();
        var temp = VariableId.New();
        var other = VariableId.New();
        var batch = Enumerable.Range(0, 100)
            .Select(i => new Reading(device, i % 2 == 0 ? temp : other, ReadingValue.FromNumber(i), Quality.Good, T0.AddMinutes(i), T0.AddMinutes(i).AddSeconds(-1)))
            .Append(new Reading(device, temp, ReadingValue.None, Quality.Timeout, T0.AddMinutes(200)))
            .Append(new Reading(device, temp, ReadingValue.FromText("ok"), Quality.Good, T0.AddMinutes(201)))
            .Append(new Reading(device, temp, ReadingValue.FromBool(true), Quality.Good, T0.AddMinutes(202)))
            .ToList();

        await repository.AddBatchAsync(batch, Ct);

        var window = await repository.QueryAsync(new ReadingQuery(device, temp, T0.AddMinutes(10), T0.AddMinutes(20)), Ct);
        window.Select(r => r.Value.Number).ShouldBe([10, 12, 14, 16, 18, 20]);
        window[0].ReceivedAt.ShouldBe(T0.AddMinutes(10));
        window[0].SourceTimestamp.ShouldBe(T0.AddMinutes(10).AddSeconds(-1));

        var allVariables = await repository.QueryAsync(new ReadingQuery(device, null, T0, T0.AddMinutes(9)), Ct);
        allVariables.Count.ShouldBe(10);

        var tail = await repository.QueryAsync(new ReadingQuery(device, temp, T0.AddMinutes(200), T0.AddMinutes(300)), Ct);
        tail.Select(r => r.Quality).ShouldBe([Quality.Timeout, Quality.Good, Quality.Good]);
        tail[1].Value.Text.ShouldBe("ok");
        tail[2].Value.Bool.ShouldBe(true);

        (await repository.QueryAsync(new ReadingQuery(device, temp, T0, T0.AddDays(1), Limit: 5), Ct)).Count.ShouldBe(5);
    }

    [Fact]
    public async Task Retention_DeletesOnlyOlderReadings()
    {
        var db = await fixture.CreateDatabaseAsync();
        var repository = new EfReadingRepository(db);
        var device = DeviceId.New();
        var variable = VariableId.New();
        await repository.AddBatchAsync(
            [.. Enumerable.Range(0, 10).Select(i => new Reading(device, variable, ReadingValue.FromNumber(i), Quality.Good, T0.AddDays(i)))],
            Ct);

        var deleted = await repository.DeleteOlderThanAsync(T0.AddDays(7), Ct);

        deleted.ShouldBe(7);
        var left = await repository.QueryAsync(new ReadingQuery(device, variable, T0, T0.AddDays(30)), Ct);
        left.Select(r => r.Value.Number).ShouldBe([7, 8, 9]);
    }

    private static async Task SaveAsync(TestDatabase db, Device device)
    {
        await using var context = db.CreateDbContext();
        var repository = new EfDeviceRepository(context);
        await repository.AddAsync(device, Ct);
        await repository.SaveChangesAsync(Ct);
    }

    private static Device NewDevice(string name)
    {
        var device = Device.Create(name, "PLC", ProtocolType.ModbusTcp, TimeSpan.FromSeconds(1)).Value;
        device.ConfigureConnection(ModbusTcpConnectionSettings.Create("10.0.0.7", 502, 3, TimeSpan.FromSeconds(2), ModbusFunction.HoldingRegisters, 100).Value);
        return device;
    }

    private static VariableDefinition Var(string name, int offset) =>
        new(name, null, DataType.UInt16, ModbusAddress.Create(offset).Value);
}

public sealed class SqliteRepositoryTests(SqliteFixture fixture) : RepositoryTests(fixture), IClassFixture<SqliteFixture>;

public sealed class PostgresRepositoryTests(PostgresFixture fixture) : RepositoryTests(fixture), IClassFixture<PostgresFixture>;
