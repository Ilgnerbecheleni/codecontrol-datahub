using System.Data.Common;
using CodeControl.Application.Devices;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Storage;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Simulation;
using CodeControl.Core.Storage;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Historian.External;
using CodeControl.Historian.Local;
using CodeControl.Historian.Recording;
using CodeControl.Runtime.Buffering;
using Dapper;

namespace CodeControl.IntegrationTests;

/// <summary>Histórico local, limpeza e buffer offline com SQLite real (sempre executados).</summary>
public sealed class HistorianTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    private StorageRuntimeService Storage => _env.Get<StorageRuntimeService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.StopAsync();
        await Storage.StopAsync(CancellationToken.None);
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task EnablingHistoryWhileRunning_NeverRejectsRecords()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var v = TestEnvironment.SimulatedVariable(device.Id, $"V{i}", new SimulatorSignalSettings(SimulatorSignalType.Random, 0, 100));
            ids.Add((await _env.Get<VariableService>().CreateAsync(v)).Value.Id);
        }

        await Storage.StartAsync(CancellationToken.None);
        await Runtime.StartAsync();
        await Task.Delay(500);
        foreach (var id in ids)
        {
            var v = (await _env.Get<VariableService>().GetAsync(id))!;
            v.StoreHistory = true;
            v.StorageIntervalMs = 200;
            v.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.Periodic }.Write();
            (await _env.Get<VariableService>().UpdateAsync(v)).IsSuccess.ShouldBeTrue();
            _ = Runtime.ReloadConfigurationAsync(); // como a interface faz a cada alteração (sem esperar)
            await Task.Delay(150);
        }

        await Task.Delay(3000);
        var status = await Storage.GetStatusAsync();
        status.Local.RecordsWritten.ShouldBeGreaterThan(0);
        status.Local.RejectedRecords.ShouldBe(0);
    }

    [Fact]
    public async Task PeriodicVariable_IsRecordedInHistoryDb_WithOriginalTypeAndQuality()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var temperature = TestEnvironment.SimulatedVariable(device.Id, "Temperatura", new SimulatorSignalSettings(SimulatorSignalType.Constant, 850.5, 850.5));
        temperature.DataType = DataType.Float32;
        temperature.StoreHistory = true;
        temperature.StorageIntervalMs = 200;
        temperature.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.Periodic }.Write();
        var counter = TestEnvironment.SimulatedVariable(device.Id, "Contador", new SimulatorSignalSettings(SimulatorSignalType.Constant, 42, 42));
        counter.DataType = DataType.Int32;
        counter.StoreHistory = true;
        counter.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.OnChange }.Write();
        (await _env.Get<VariableService>().CreateAsync(temperature)).IsSuccess.ShouldBeTrue();
        (await _env.Get<VariableService>().CreateAsync(counter)).IsSuccess.ShouldBeTrue();

        await Storage.StartAsync(CancellationToken.None);
        await Runtime.StartAsync();

        var history = Storage.History;
        var records = await Eventually.GetAsync(
            () => history.Query(temperature.Id, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), DataType.Float32),
            r => r.Count >= 4,
            timeoutMs: 8000,
            describe: r => $"{r.Count} registro(s)");
        records.ShouldAllBe(r => r.Quality == DataQuality.Good && Math.Abs(r.Value.Number - 850.5) < 1e-3);
        var spacing = records.Zip(records.Skip(1), (a, b) => (b.Timestamp - a.Timestamp).TotalMilliseconds).ToList();
        spacing.ShouldAllBe(ms => ms >= 189, $"Intervalos: {string.Join(", ", spacing)}");

        // Por alteração com valor constante: um único registro, gravado como inteiro.
        await Task.Delay(600);
        var counted = history.Query(counter.Id, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), DataType.Int32);
        counted.Count.ShouldBe(1);
        using var connection = history.Open();
        connection.ExecuteScalar<long?>("SELECT IntegerValue FROM HistoryView WHERE VariableName = 'Contador';").ShouldBe(42);
        connection.ExecuteScalar<string>("SELECT Quality FROM HistoryView WHERE VariableName = 'Contador';").ShouldBe("GOOD");

        var status = await Storage.GetStatusAsync();
        status.Local.RecordsWritten.ShouldBeGreaterThanOrEqualTo(5);
        status.Local.DroppedSamples.ShouldBe(0);
        status.Local.LastError.ShouldBeNull();
    }

    [Fact]
    public async Task CustomLocalTable_NeedsApprovedStructure_ThenWritesOneRowPerInterval()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var temperature = TestEnvironment.SimulatedVariable(device.Id, "Temperatura", new SimulatorSignalSettings(SimulatorSignalType.Constant, 850, 850));
        var current = TestEnvironment.SimulatedVariable(device.Id, "Corrente", new SimulatorSignalSettings(SimulatorSignalType.Constant, 3200, 3200));
        current.DataType = DataType.Int32;
        (await _env.Get<VariableService>().CreateAsync(temperature)).IsSuccess.ShouldBeTrue();
        (await _env.Get<VariableService>().CreateAsync(current)).IsSuccess.ShouldBeTrue();
        var saved = await _env.Get<StorageConfigurationService>().SaveTableAsync(new StorageTable
        {
            Name = "Forno 01",
            TableName = "Forno01",
            IntervalMs = 250,
            IncludeQualityColumns = true,
            Enabled = true,
            Columns = [new(temperature.Id, "Temperatura"), new(current.Id, "Corrente")],
        });
        saved.IsSuccess.ShouldBeTrue(saved.ErrorMessage);

        await Storage.StartAsync(CancellationToken.None);
        var plan = await Storage.InspectStructureAsync(null);
        plan.Error.ShouldBeNull();
        plan.Items.Single().Action.ShouldBe(StructureAction.Create);
        plan.Statements.First().ShouldContain("CREATE TABLE \"Forno01\"");

        // Prévia antiga não vale: a impressão digital precisa ser a da estrutura atual.
        (await Storage.ApplyStructureAsync(null, "outra", "admin")).Success.ShouldBeFalse();
        (await Storage.ApplyStructureAsync(null, plan.Fingerprint, "admin")).Success.ShouldBeTrue();
        (await Storage.InspectStructureAsync(null)).Items.Single().Action.ShouldBe(StructureAction.Ok);
        (await _env.Get<ISchemaChangeRepository>().ListRecentAsync(10)).ShouldContain(c => c.TableName == "Forno01" && c.UserName == "admin");

        await Runtime.StartAsync();
        var preview = await Eventually.GetAsync(
            () => Storage.PreviewTableAsync(null, "Forno01", 50).GetAwaiter().GetResult(),
            p => p.Rows.Count(r => r[3] == "GOOD") >= 3,
            timeoutMs: 8000,
            describe: p => p.Error ?? $"{p.Rows.Count} linha(s)");
        preview.Columns.ShouldBe(["RecordId", "DateTimeUTC", "Temperatura", "Temperatura_Quality", "Corrente", "Corrente_Quality"]);
        var good = preview.Rows.First(r => r[3] == "GOOD");
        good[2].ShouldBe("850");
        good[4].ShouldBe("3200");

        // Uma linha por intervalo, com horário comum alinhado ao intervalo (sem duplicar o mesmo instante).
        var times = preview.Rows.Select(r => DateTime.Parse(r[1]!, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        times.Distinct().Count().ShouldBe(times.Count);
        times.ShouldAllBe(t => t.Millisecond % 250 == 0);
    }

    [Fact]
    public async Task Retention_DeletesOldRecordsInBatches_PerVariableAndGlobal_AndArchiveVerifiesBeforeDeleting()
    {
        var history = Storage.History;
        history.Initialize();
        var a = new VariableMeta(Guid.NewGuid(), Guid.NewGuid(), "Linha", "A", null, DataType.Float64, null);
        var b = new VariableMeta(Guid.NewGuid(), Guid.NewGuid(), "Linha", "B", null, DataType.Float64, null);
        history.SyncVariables([a, b]);
        var now = DateTimeOffset.UtcNow;
        var records = new List<HistoryRecord>();
        for (var i = 0; i < 3000; i++)
        {
            records.Add(new HistoryRecord(Guid.NewGuid(), a.Id, now.AddDays(-10).AddSeconds(i), VariableValue.FromNumber(i), DataQuality.Good));
            records.Add(new HistoryRecord(Guid.NewGuid(), b.Id, now.AddDays(-10).AddSeconds(i), VariableValue.FromNumber(i), DataQuality.Good));
        }

        records.Add(new HistoryRecord(Guid.NewGuid(), a.Id, now, VariableValue.FromNumber(1), DataQuality.Good));
        history.Insert(records, _ => DataType.Float64).Written.ShouldBe(6001);

        var maintenance = new HistoryMaintenance(history);
        (await maintenance.DeleteVariableOlderThanAsync(history.KeyOf(a.Id)!.Value, now.AddDays(-1), 500, CancellationToken.None)).ShouldBe(3000);
        history.CountRecords().ShouldBe(3001);
        (await maintenance.TrimVariableAsync(history.KeyOf(b.Id)!.Value, 1000, 400, CancellationToken.None)).ShouldBe(2000);
        history.CountRecords().ShouldBe(1001);

        var archive = Path.Combine(_env.Root, "arquivo");
        (await maintenance.ArchiveOldestAsync(600, 250, archive, CancellationToken.None)).ShouldBe(600);
        history.CountRecords().ShouldBe(401);
        var file = Directory.GetFiles(archive, "history-archive-*.db").Single();
        using (var archived = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            archived.Open();
            archived.ExecuteScalar<long>("SELECT COUNT(1) FROM History;").ShouldBe(600);
            archived.ExecuteScalar<long>("SELECT COUNT(1) FROM Variables;").ShouldBe(1);
        }

        // Variáveis, configurações e o registro recente continuam.
        using var connection = history.Open();
        connection.ExecuteScalar<long>("SELECT COUNT(1) FROM Variables;").ShouldBe(2);
        history.Query(a.Id, now.AddMinutes(-1), now.AddMinutes(1), DataType.Float64).Count.ShouldBe(1);
    }

    [Fact]
    public async Task StopAndAlert_BlocksLocalHistory_AndCountsRejectedRecords()
    {
        var history = Storage.History;
        history.Initialize();
        var meta = new VariableMeta(Guid.NewGuid(), Guid.NewGuid(), "Linha", "A", null, DataType.Float64, null);
        history.SyncVariables([meta]);
        history.Insert([.. Enumerable.Range(0, 150).Select(i => new HistoryRecord(Guid.NewGuid(), meta.Id, DateTimeOffset.UtcNow, VariableValue.FromNumber(i), DataQuality.Good))], _ => DataType.Float64);

        var retention = _env.Get<RetentionService>();
        var limits = new StorageLimits { MaxRecords = 100, RetentionDays = 0, LimitAction = StorageLimitAction.StopAndAlert, MinFreeDiskMb = 0, MaxSizeMb = 0 };
        (await retention.RunCycleAsync(limits, Path.Combine(_env.Root, "arquivo"), CancellationToken.None)).ShouldBe(0);
        var recorder = _env.Get<HistoryRecorder>();
        recorder.BlockedReason.ShouldNotBeNull();
        retention.Alerts.ShouldContain(a => a.Message.Contains("limite", StringComparison.OrdinalIgnoreCase));
        history.CountRecords().ShouldBe(150); // nada foi apagado

        (await retention.RunCycleAsync(limits with { MaxRecords = 1_000 }, Path.Combine(_env.Root, "arquivo"), CancellationToken.None)).ShouldBe(0);
        recorder.BlockedReason.ShouldBeNull();

        (await retention.RunCycleAsync(limits with { LimitAction = StorageLimitAction.DeleteOldest }, Path.Combine(_env.Root, "arquivo"), CancellationToken.None)).ShouldBe(50);
        history.CountRecords().ShouldBe(100);
    }

    [Fact]
    public void Buffer_EnforcesCapacity_CountsDiscards_AndSurvivesReopen()
    {
        var path = Path.Combine(_env.Root, "buffer-teste", "buffer.db");
        var buffer = new BufferDatabase(path);
        buffer.Initialize();
        BufferEntry Entry(int i) => new("history", Guid.CreateVersion7(), DateTimeOffset.UtcNow.AddSeconds(i), $"{{\"n\":{i}}}");

        buffer.Enqueue("db:a", [.. Enumerable.Range(0, 8).Select(Entry)], new BufferLimits(10, DiscardOldest: true)).Accepted.ShouldBe(8);
        var result = buffer.Enqueue("db:a", [.. Enumerable.Range(8, 5).Select(Entry)], new BufferLimits(10, DiscardOldest: true));
        result.ShouldBe(new BufferEnqueueResult(5, 3));
        buffer.Count("db:a").ShouldBe(10);
        buffer.Peek("db:a", 1).Single().Payload.ShouldBe("{\"n\":3}"); // os 3 mais antigos saíram

        var rejected = buffer.Enqueue("db:a", [Entry(99)], new BufferLimits(10, DiscardOldest: false));
        rejected.ShouldBe(new BufferEnqueueResult(0, 1));
        buffer.Discarded("db:a").ShouldBe(4);

        // Mesmo RecordId não entra duas vezes.
        var same = Entry(100);
        buffer.Enqueue("db:b", [same, same], new BufferLimits(10, true)).Accepted.ShouldBe(1);

        var reopened = new BufferDatabase(path);
        reopened.Initialize();
        reopened.Count("db:a").ShouldBe(10);
        var batch = reopened.Peek("db:a", 4);
        reopened.Remove("db:a", [.. batch.Select(i => i.Sequence)]);
        reopened.Count("db:a").ShouldBe(6);
        reopened.Expire("db:a", DateTimeOffset.UtcNow.AddDays(1)).ShouldBe(6);
        reopened.Discarded("db:a").ShouldBe(10);
    }
}

/// <summary>
/// Bancos externos reais. Cada teste lê a conexão de uma variável de ambiente
/// (CODECONTROL_TEST_POSTGRES, _MYSQL, _MARIADB, _SQLSERVER) no formato
/// "host=...;port=...;database=...;user=...;password=..."; sem ela, o teste é marcado como ignorado (não passa em silêncio).
/// O CI roda esses testes num job Linux com os quatro bancos.
/// </summary>
public sealed class ExternalDatabaseTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;

    public static TheoryData<ExternalDatabaseKind> Kinds => [ExternalDatabaseKind.PostgreSql, ExternalDatabaseKind.MySql, ExternalDatabaseKind.MariaDb, ExternalDatabaseKind.SqlServer];

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    private StorageRuntimeService Storage => _env.Get<StorageRuntimeService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.StopAsync();
        await Storage.StopAsync(CancellationToken.None);
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task TestConnection_BeforeSaving_ChecksCredentialsWithoutSavingAnything(ExternalDatabaseKind kind)
    {
        var real = Configured(kind);
        var config = _env.Get<StorageConfigurationService>();
        ExternalDatabase Draft(int port, Guid? id = null) => new()
        {
            Id = id ?? Guid.CreateVersion7(),
            Name = $"Rascunho {kind}", Kind = kind, Host = real.Host, Port = port, Database = real.Database, UserName = real.UserName,
            TimeoutSeconds = 3, TrustServerCertificate = true, VariablesTable = "V", HistoryTable = "H",
        };

        var ok = await config.TestDatabaseSettingsAsync(Draft(real.Port), SecretUpdate.Set(real.Password!));
        ok.IsSuccess.ShouldBeTrue("erro: " + ok.ErrorMessage);
        ok.Value.ShouldContain("Conectado");
        var wrong = await config.TestDatabaseSettingsAsync(Draft(real.Port), SecretUpdate.Set(real.Password + "x"));
        wrong.IsFailure.ShouldBeTrue();
        wrong.ErrorMessage.ShouldContain("Falha ao conectar");
        (await config.TestDatabaseSettingsAsync(Draft(1), SecretUpdate.Set(real.Password!))).IsFailure.ShouldBeTrue();
        (await config.ListDatabasesAsync()).ShouldBeEmpty();

        // Editando um banco salvo com a senha em branco ("manter"): usa a senha guardada.
        var saved = Draft(real.Port);
        (await config.SaveDatabaseAsync(saved, SecretUpdate.Set(real.Password!))).IsSuccess.ShouldBeTrue();
        var edit = Draft(real.Port, saved.Id);
        (await config.TestDatabaseSettingsAsync(edit, SecretUpdate.Keep)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task StoreAndForward_KeepsRecordsWhileOffline_ThenDeliversWithoutDuplicates(ExternalDatabaseKind kind)
    {
        var real = Configured(kind);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var config = _env.Get<StorageConfigurationService>();

        // Começa apontando para uma porta fechada: o banco está "fora".
        var database = new ExternalDatabase
        {
            Name = $"Teste {kind}", Kind = kind, Host = real.Host, Port = 1, Database = real.Database, UserName = real.UserName,
            TimeoutSeconds = 2, WriteIntervalMs = 200, BatchSize = 50, RecoveryRecordsPerSecond = 5000, Enabled = true,
            VariablesTable = $"Var_{suffix}", HistoryTable = $"Hist_{suffix}", TrustServerCertificate = true,
        };
        (await config.SaveDatabaseAsync(database, SecretUpdate.Set(real.Password!))).IsSuccess.ShouldBeTrue();

        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var variable = TestEnvironment.SimulatedVariable(device.Id, "Pressão", new SimulatorSignalSettings(SimulatorSignalType.Ramp, 0, 1000, 5));
        variable.StoreHistory = true;
        variable.StorageIntervalMs = 100;
        variable.StorageTargets = new StorageTargetSet(true, [database.Id]).Format();
        variable.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.Periodic }.Write();
        (await _env.Get<VariableService>().CreateAsync(variable)).IsSuccess.ShouldBeTrue();

        await Storage.StartAsync(CancellationToken.None);
        await Runtime.StartAsync();
        var offline = await Eventually.GetAsync(
            () => Storage.GetStatusAsync().GetAwaiter().GetResult().Destinations.Single(),
            d => d.Pending >= 10 && !d.Available && d.LastError is not null,
            timeoutMs: 15000,
            describe: d => $"pendentes {d.Pending}, disponível {d.Available}, erro {d.LastError}");
        offline.UnavailableSince.ShouldNotBeNull();

        // Banco "volta": porta correta, cria a estrutura com prévia aprovada.
        database.Port = real.Port;
        (await config.SaveDatabaseAsync(database, SecretUpdate.Keep)).IsSuccess.ShouldBeTrue();
        await Storage.ReloadAsync();
        var plan = await Storage.InspectStructureAsync(database.Id);
        plan.Error.ShouldBeNull();
        plan.Items.Select(i => i.Action).ShouldBe([StructureAction.Create, StructureAction.Create]);
        (await Storage.ApplyStructureAsync(database.Id, plan.Fingerprint, "admin")).Success.ShouldBeTrue();
        (await Storage.TestDatabaseAsync(database.Id)).Success.ShouldBeTrue();

        await Runtime.StopAsync();
        // As últimas amostras ainda podem estar a caminho do gravador quando a aquisição para: espera o envio
        // alcançar tudo o que foi gravado localmente (não só "pendentes = 0" num instante).
        int LocalCount() => Storage.History.Query(variable.Id, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1), DataType.Float32).Count;

        // No Windows do CI o gravador às vezes recebe as últimas amostras mais de um segundo depois do Stop:
        // espera o histórico local parar de crescer antes de comparar os dois destinos.
        var previous = -1;
        for (var i = 0; i < 20 && LocalCount() is var current && current != previous; i++)
        {
            previous = current;
            await Task.Delay(1500);
        }

        var drained = await Eventually.GetAsync(
            () => Storage.GetStatusAsync().GetAwaiter().GetResult().Destinations.Single(),
            d => d.Available && d.Pending == 0 && d.Sent > 0 && d.Sent == LocalCount(),
            timeoutMs: 20000,
            describe: d => $"pendentes {d.Pending}, enviados {d.Sent}, locais {LocalCount()}, erro {d.LastError}");

        var dialect = SqlDialects.For(kind);
        var table = dialect.Qualify(database.EffectiveSchema, database.HistoryTable);
        await using var connection = _env.Get<DatabaseConnectionFactory>().Create(database);
        await connection.OpenAsync();
        var (rows, distinct) = await connection.QuerySingleAsync<(long, long)>($"SELECT COUNT(*), COUNT(DISTINCT {dialect.Quote("RecordId")}) FROM {table}");
        rows.ShouldBe(drained.Sent);
        distinct.ShouldBe(rows);
        var local = Storage.History.Query(variable.Id, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1), DataType.Float32);
        rows.ShouldBe(local.Count); // mesmos registros nos dois destinos, com o horário original

        // Reenvio do mesmo lote (ex.: queda depois do COMMIT e antes de limpar o buffer) não duplica.
        var sample = await connection.QueryAsync<HistoryPayloadRow>($"SELECT * FROM {table}");
        var again = sample.Take(5).Select(r => (r.RecordGuid, new HistoryPayload(variable.Id, 0, r.NumericValue, null, null, null, "GOOD"))).ToList();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            (await TableWriter.WriteHistoryAsync(connection, transaction, dialect, database.EffectiveSchema, TableSpecs.History(database.HistoryTable), again, CancellationToken.None)).ShouldBe(0);
            await transaction.CommitAsync();
        }

        (await connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table}")).ShouldBe(rows);
        (await connection.ExecuteScalarAsync<string>($"SELECT {dialect.Quote("Name")} FROM {dialect.Qualify(database.EffectiveSchema, database.VariablesTable)}")).ShouldBe("Pressão");

        await DropAsync(connection, dialect, database.EffectiveSchema, database.HistoryTable, database.VariablesTable);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task CustomTable_OnExternalDatabase_GetsPreviewedStructure_AndRows(ExternalDatabaseKind kind)
    {
        var real = Configured(kind);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var config = _env.Get<StorageConfigurationService>();
        real.Enabled = true;
        real.VariablesTable = $"Var_{suffix}";
        real.HistoryTable = $"Hist_{suffix}";
        real.WriteIntervalMs = 200;
        var password = real.Password!;
        (await config.SaveDatabaseAsync(real.ToEntity(), SecretUpdate.Set(password))).IsSuccess.ShouldBeTrue();
        var database = (await config.ListDatabasesAsync()).Single();

        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var temperature = TestEnvironment.SimulatedVariable(device.Id, "Temperatura", new SimulatorSignalSettings(SimulatorSignalType.Constant, 850.5, 850.5));
        var running = TestEnvironment.SimulatedVariable(device.Id, "Ligado", new SimulatorSignalSettings(SimulatorSignalType.Constant, 1, 1));
        running.DataType = DataType.Boolean;
        (await _env.Get<VariableService>().CreateAsync(temperature)).IsSuccess.ShouldBeTrue();
        (await _env.Get<VariableService>().CreateAsync(running)).IsSuccess.ShouldBeTrue();
        var tableName = $"Forno_{suffix}";
        (await config.SaveTableAsync(new StorageTable
        {
            Name = "Forno", TableName = tableName, DestinationId = database.Id, IntervalMs = 200, Enabled = true, IncludeQualityColumns = true,
            Columns = [new(temperature.Id, "Temperatura"), new(running.Id, "Ligado")],
        })).IsSuccess.ShouldBeTrue();

        await Storage.StartAsync(CancellationToken.None);
        var plan = await Storage.InspectStructureAsync(database.Id);
        plan.Error.ShouldBeNull();
        plan.Items.Count.ShouldBe(3);
        (await Storage.ApplyStructureAsync(database.Id, plan.Fingerprint, "admin")).Success.ShouldBeTrue();
        (await Storage.ListTablesAsync(database.Id)).ShouldContain(t => string.Equals(t, tableName, StringComparison.OrdinalIgnoreCase));

        await Runtime.StartAsync();
        var preview = await Eventually.GetAsync(
            () => Storage.PreviewTableAsync(database.Id, tableName, 20).GetAwaiter().GetResult(),
            p => p.Rows.Count(r => r[3] == "GOOD") >= 3,
            timeoutMs: 15000,
            describe: p => p.Error ?? $"{p.Rows.Count} linha(s); destino: {Storage.GetStatusAsync().GetAwaiter().GetResult().Destinations.Single().LastError}");
        var good = preview.Rows.First(r => r[3] == "GOOD");
        double.Parse(good[2]!, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(850.5, 1e-3);
        good[4].ShouldBeOneOf("True", "1");

        // Acrescentar uma coluna: só ADD COLUMN, nunca alteração das existentes.
        var tables = await config.ListTablesAsync();
        var edited = tables.Single();
        var pressure = TestEnvironment.SimulatedVariable(device.Id, "Pressão");
        (await _env.Get<VariableService>().CreateAsync(pressure)).IsSuccess.ShouldBeTrue();
        edited.Columns.Add(new(pressure.Id, "Pressao"));
        (await config.SaveTableAsync(edited)).IsSuccess.ShouldBeTrue();
        var update = await Storage.InspectStructureAsync(database.Id);
        var item = update.Items.Single(i => string.Equals(i.Table, tableName, StringComparison.OrdinalIgnoreCase));
        item.Action.ShouldBe(StructureAction.AddColumns);
        item.Statements.Count.ShouldBe(2);
        item.Statements.ShouldAllBe(s => s.StartsWith("ALTER TABLE", StringComparison.Ordinal));

        await Runtime.StopAsync();
        await using var connection = _env.Get<DatabaseConnectionFactory>().Create(database);
        await connection.OpenAsync();
        await DropAsync(connection, SqlDialects.For(kind), database.EffectiveSchema, tableName, database.HistoryTable, database.VariablesTable);
    }

    private static async Task DropAsync(DbConnection connection, SqlDialect dialect, string? schema, params string[] tables)
    {
        foreach (var table in tables)
        {
            await connection.ExecuteAsync($"DROP TABLE {dialect.Qualify(schema, table)}");
        }
    }

    private static TestDatabase Configured(ExternalDatabaseKind kind)
    {
        var name = $"CODECONTROL_TEST_{kind switch { ExternalDatabaseKind.PostgreSql => "POSTGRES", ExternalDatabaseKind.SqlServer => "SQLSERVER", _ => kind.ToString().ToUpperInvariant() }}";
        var text = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(text))
        {
            Assert.Skip($"Defina {name} para testar com {kind.DisplayName()} real.");
        }

        var parts = text.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0].Trim().ToLowerInvariant(), p => p.Length > 1 ? p[1] : string.Empty);
        return new TestDatabase
        {
            Kind = kind,
            Host = parts.GetValueOrDefault("host", "127.0.0.1"),
            Port = int.Parse(parts.GetValueOrDefault("port", kind.DefaultPort().ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.CultureInfo.InvariantCulture),
            Database = parts["database"],
            UserName = parts["user"],
            Password = parts["password"],
        };
    }

    private sealed class TestDatabase
    {
        public ExternalDatabaseKind Kind { get; init; }

        public string Host { get; init; } = string.Empty;

        public int Port { get; init; }

        public string Database { get; init; } = string.Empty;

        public string UserName { get; init; } = string.Empty;

        public string? Password { get; init; }

        public bool Enabled { get; set; }

        public string VariablesTable { get; set; } = "Variables";

        public string HistoryTable { get; set; } = "History";

        public int WriteIntervalMs { get; set; } = 1000;

        public ExternalDatabase ToEntity() => new()
        {
            Name = $"Teste {Kind}", Kind = Kind, Host = Host, Port = Port, Database = Database, UserName = UserName, TimeoutSeconds = 10,
            WriteIntervalMs = WriteIntervalMs, Enabled = Enabled, VariablesTable = VariablesTable, HistoryTable = HistoryTable, TrustServerCertificate = true,
        };
    }

    private sealed class HistoryPayloadRow
    {
        public object RecordId { get; set; } = string.Empty;

        public double? NumericValue { get; set; }

        public Guid RecordGuid => RecordId is Guid g ? g : Guid.Parse(RecordId.ToString()!);
    }
}
