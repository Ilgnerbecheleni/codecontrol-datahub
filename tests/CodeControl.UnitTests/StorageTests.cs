using CodeControl.Contracts;
using CodeControl.Core.Storage;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Historian.External;

namespace CodeControl.UnitTests;

public class StoragePolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static VariableValue N(double v) => VariableValue.FromNumber(v);

    private static bool Store(VariableStorageSettings s, StorageDecisionState state, double value, double secondsAfter, int? interval = null, double deadband = 0, DataQuality q = DataQuality.Good)
    {
        var at = T0.AddSeconds(secondsAfter);
        var store = StoragePolicyEvaluator.ShouldStore(s, interval, deadband, state, N(value), q, at);
        if (store)
        {
            state.Remember(N(value), q, at);
        }

        return store;
    }

    [Fact]
    public void Periodic_StoresFirstThenOncePerInterval()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.Periodic };
        var state = new StorageDecisionState();
        Store(s, state, 1, 0, 1000).ShouldBeTrue();
        Store(s, state, 2, 0.5, 1000).ShouldBeFalse();
        Store(s, state, 3, 1.0, 1000).ShouldBeTrue();
        Store(s, state, 4, 1.9, 1000).ShouldBeFalse();
        Store(s, state, 5, 2.0, 1000).ShouldBeTrue();
        Store(s, state, 6, 2.98, 1000).ShouldBeTrue(); // até 5% antes (variação do relógio) ainda conta como o próximo período
    }

    [Fact]
    public void OnChange_IgnoresRepeatedValues()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.OnChange };
        var state = new StorageDecisionState();
        Store(s, state, 1, 0).ShouldBeTrue();
        Store(s, state, 1, 1).ShouldBeFalse();
        Store(s, state, 2, 2).ShouldBeTrue();
        Store(s, state, 2, 3).ShouldBeFalse();
    }

    [Fact]
    public void Deadband_ComparesWithLastStoredValueNotLastReading()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.Deadband };
        var state = new StorageDecisionState();
        Store(s, state, 100, 0, deadband: 2).ShouldBeTrue();
        Store(s, state, 101, 1, deadband: 2).ShouldBeFalse();
        Store(s, state, 101.9, 2, deadband: 2).ShouldBeFalse();
        Store(s, state, 102, 3, deadband: 2).ShouldBeTrue(); // variou 2 em relação ao último salvo (100)
        Store(s, state, 100.5, 4, deadband: 2).ShouldBeFalse();
    }

    [Fact]
    public void Percent_UsesLastStoredValue_AndZeroMeansAnyChange()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.Percent, PercentChange = 5 };
        var state = new StorageDecisionState();
        Store(s, state, 200, 0).ShouldBeTrue();
        Store(s, state, 209, 1).ShouldBeFalse(); // 4,5 %
        Store(s, state, 210, 2).ShouldBeTrue();  // 5 %
        var zero = new StorageDecisionState();
        Store(s, zero, 0, 0).ShouldBeTrue();
        Store(s, zero, 0, 1).ShouldBeFalse();
        Store(s, zero, 0.001, 2).ShouldBeTrue();
    }

    [Fact]
    public void Hybrid_StoresOnChangeAndAfterMaxInterval()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.Hybrid, MaxIntervalMs = 10_000 };
        var state = new StorageDecisionState();
        Store(s, state, 5, 0).ShouldBeTrue();
        Store(s, state, 5, 5).ShouldBeFalse();
        Store(s, state, 5, 10).ShouldBeTrue(); // intervalo máximo sem gravação
        Store(s, state, 6, 11).ShouldBeTrue(); // alteração
    }

    [Fact]
    public void QualityChange_IsAlwaysStored()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.Periodic };
        var state = new StorageDecisionState();
        Store(s, state, 1, 0, 60_000).ShouldBeTrue();
        Store(s, state, 1, 1, 60_000, q: DataQuality.Bad).ShouldBeTrue();
        Store(s, state, 1, 2, 60_000, q: DataQuality.Bad).ShouldBeFalse();
        Store(s, state, 1, 3, 60_000).ShouldBeTrue();
    }

    [Fact]
    public void Waiting_IsNeverStored()
    {
        var state = new StorageDecisionState();
        StoragePolicyEvaluator.ShouldStore(new VariableStorageSettings(), 1000, 0, state, VariableValue.None, DataQuality.Waiting, T0).ShouldBeFalse();
    }

    [Fact]
    public void Event_StoresWhileConditionHolds_AndMarksTheEnd()
    {
        var s = new VariableStorageSettings { Policy = StoragePolicy.Event, EventOperator = ConditionOperator.GreaterThan, EventThreshold = 800 };
        var state = new StorageDecisionState();
        Store(s, state, 700, 0, 1000).ShouldBeFalse();
        Store(s, state, 810, 1, 1000).ShouldBeTrue();
        Store(s, state, 820, 1.5, 1000).ShouldBeFalse(); // dentro do intervalo
        Store(s, state, 830, 2, 1000).ShouldBeTrue();
        Store(s, state, 790, 3, 1000).ShouldBeTrue();    // primeira leitura fora da condição: fim do evento
        Store(s, state, 780, 4, 1000).ShouldBeFalse();
    }

    [Theory]
    [InlineData(TriggerEdge.Rising, false, true, true)]
    [InlineData(TriggerEdge.Rising, true, false, false)]
    [InlineData(TriggerEdge.Falling, true, false, true)]
    [InlineData(TriggerEdge.Both, true, false, true)]
    [InlineData(TriggerEdge.Both, true, true, false)]
    public void Trigger_DetectsConfiguredEdge(TriggerEdge edge, bool before, bool now, bool expected) =>
        StoragePolicyEvaluator.IsTriggered(edge, before, now).ShouldBe(expected);

    [Fact]
    public void Trigger_FirstReadingIsNotAnEdge() =>
        StoragePolicyEvaluator.IsTriggered(TriggerEdge.Both, null, true).ShouldBeFalse();

    [Fact]
    public void Trigger_PolicyNeverStoresByItsOwnReading() =>
        StoragePolicyEvaluator.ShouldStore(new VariableStorageSettings { Policy = StoragePolicy.Trigger }, null, 0, new StorageDecisionState(), N(1), DataQuality.Good, T0).ShouldBeFalse();
}

public class StorageConfigurationTests
{
    [Fact]
    public void Targets_RoundTripAndDefaultToLocal()
    {
        var id = Guid.NewGuid();
        var set = StorageTargetSet.Parse($"local, {id}, {id}, lixo");
        set.Local.ShouldBeTrue();
        set.External.ShouldBe([id]);
        var again = StorageTargetSet.Parse(set.Format());
        again.Local.ShouldBeTrue();
        again.External.ShouldBe([id]);
        StorageTargetSet.Parse(null).ShouldBeSameAs(StorageTargetSet.Default);
        StorageTargetSet.Parse($"{id}").Local.ShouldBeFalse();
    }

    [Theory]
    [InlineData("Forno01", true)]
    [InlineData("_Linha_2", true)]
    [InlineData("2Forno", false)]
    [InlineData("Forno 01", false)]
    [InlineData("Forno;DROP", false)]
    [InlineData("Temperatura\"", false)]
    [InlineData("Pressão", false)]
    public void Identifiers_AcceptOnlySafeNames(string name, bool valid) => SqlIdentifier.IsValid(name).ShouldBe(valid);

    [Theory]
    [InlineData("Temperatura do forno", "Temperatura_do_forno")]
    [InlineData("Pressão (bar)", "Pressao_bar")]
    [InlineData("1º estágio", "_1_estagio")]
    public void Identifiers_SuggestSafeNames(string text, string expected) => SqlIdentifier.Suggest(text).ShouldBe(expected);

    [Fact]
    public void VariableValidator_RequiresDestinationAndValidPolicy()
    {
        var variable = new Variable { DeviceId = Guid.NewGuid(), Name = "Temperatura", DataType = DataType.Float32, StoreHistory = true, StorageTargets = "" };
        variable.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.Deadband }.Write();
        variable.StorageIntervalMs = 1000;
        var errors = VariableValidator.Validate(variable, Core.Devices.ProtocolType.Simulator).ToList();
        errors.ShouldContain(e => e.Field == "Deadband");

        variable.Deadband = 2;
        VariableValidator.Validate(variable, Core.Devices.ProtocolType.Simulator).ShouldBeEmpty();

        variable.StorageTargets = Guid.NewGuid().ToString(); // só externo
        VariableValidator.Validate(variable, Core.Devices.ProtocolType.Simulator).ShouldBeEmpty();
    }

    [Fact]
    public void Limits_ValidateRanges()
    {
        new StorageLimits().Validate().ShouldBeEmpty();
        new StorageLimits { MaxSizeMb = 10 }.Validate().ShouldContain(e => e.Field == nameof(StorageLimits.MaxSizeMb));
        new StorageLimits { Directory = "relativo" }.Validate().ShouldContain(e => e.Field == nameof(StorageLimits.Directory));
        StorageLimits.Read(new StorageLimits { RetentionDays = 30, LimitAction = StorageLimitAction.ArchiveThenDelete }.Write())
            .ShouldBe(new StorageLimits { RetentionDays = 30, LimitAction = StorageLimitAction.ArchiveThenDelete });
    }

    [Fact]
    public void StorageTable_RejectsDuplicateAndReservedColumns()
    {
        var v = Guid.NewGuid();
        var table = new StorageTable
        {
            Name = "Forno",
            TableName = "Forno01",
            IncludeQualityColumns = true,
            Columns = [new(v, "Temperatura"), new(Guid.NewGuid(), "Temperatura_Quality")],
        };
        table.Validate().ShouldContain(e => e.Message.Contains("repetida", StringComparison.Ordinal));
        table.Columns = [new(v, StorageTable.TimestampColumn)];
        table.Validate().ShouldContain(e => e.Message.Contains("reservada", StringComparison.Ordinal));
    }

    [Fact]
    public void ExternalDatabase_RequiresUserUnlessIntegrated()
    {
        var db = new ExternalDatabase { Name = "Fábrica", Kind = ExternalDatabaseKind.SqlServer, Host = "srv", Port = 1433, Database = "Planta" };
        db.Validate().ShouldContain(e => e.Field == nameof(ExternalDatabase.UserName));
        db.IntegratedSecurity = true;
        db.Validate().ShouldBeEmpty();
        db.Kind = ExternalDatabaseKind.PostgreSql;
        db.Validate().ShouldContain(e => e.Field == nameof(ExternalDatabase.IntegratedSecurity));
        db.EffectiveSchema.ShouldBe("public");
    }
}

public class StorageSqlTests
{
    [Fact]
    public void HistoryColumns_PreserveOriginalTypes()
    {
        HistoryColumns.From(DataType.Int32, VariableValue.FromNumber(42)).ShouldBe(new HistoryColumns(null, 42, null, null));
        HistoryColumns.From(DataType.Float32, VariableValue.FromNumber(1.5)).ShouldBe(new HistoryColumns(1.5, null, null, null));
        HistoryColumns.From(DataType.Boolean, VariableValue.FromBoolean(true)).ShouldBe(new HistoryColumns(null, null, true, null));
        HistoryColumns.From(DataType.String, VariableValue.FromText("OPERANDO")).ShouldBe(new HistoryColumns(null, null, null, "OPERANDO"));
        HistoryColumns.From(DataType.Int32, VariableValue.FromNumber(1.5)).Numeric.ShouldBe(1.5); // não arredonda em silêncio
        new HistoryColumns(null, 42, null, null).ToValue(DataType.Int32).ShouldBe(VariableValue.FromNumber(42));
    }

    [Theory]
    [InlineData(ExternalDatabaseKind.PostgreSql, "ON CONFLICT (\"RecordId\") DO NOTHING")]
    [InlineData(ExternalDatabaseKind.MySql, "ON DUPLICATE KEY UPDATE `RecordId` = `RecordId`")]
    [InlineData(ExternalDatabaseKind.SqlServer, "WHERE NOT EXISTS (SELECT 1 FROM [dbo].[History] WITH (UPDLOCK, HOLDLOCK) WHERE [RecordId] = @p0)")]
    public void Insert_IsIdempotentInEveryDialect(ExternalDatabaseKind kind, string expected)
    {
        var dialect = SqlDialects.For(kind);
        var spec = TableSpecs.History("History");
        dialect.InsertIdempotent(kind == ExternalDatabaseKind.SqlServer ? "dbo" : null, "History", spec.Columns.Select(c => c.Name).ToList(), "RecordId")
            .ShouldContain(expected);
    }

    [Fact]
    public void Planner_CreatesMissingTables_AddsMissingColumns_AndNeverAltersTypes()
    {
        var dialect = PostgreSqlDialect.Instance;
        var specs = new[] { TableSpecs.Variables("Variables"), TableSpecs.History("History") };
        var existing = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["History"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["RecordId"] = "uuid", ["VariableId"] = "uuid", ["TimestampUTC"] = "timestamp with time zone", ["NumericValue"] = "double precision",
                ["IntegerValue"] = "bigint", ["BooleanValue"] = "boolean", ["StringValue"] = "character varying", ["Extra"] = "text",
            },
        };

        var plan = SchemaPlanner.Plan(dialect, "public", "teste", specs, existing);
        plan.Items[0].Action.ShouldBe(StructureAction.Create);
        plan.Items[0].Statements[0].ShouldStartWith("CREATE TABLE \"public\".\"Variables\"");
        plan.Items[1].Action.ShouldBe(StructureAction.AddColumns);
        plan.Items[1].Statements.ShouldBe(["ALTER TABLE \"public\".\"History\" ADD COLUMN \"Quality\" varchar(200) NULL"]);
        plan.Items[1].Notes.ShouldContain(n => n.Contains("Extra", StringComparison.Ordinal));

        existing["History"]["Quality"] = "integer";
        var conflict = SchemaPlanner.Plan(dialect, "public", "teste", specs, existing);
        conflict.Items[1].Action.ShouldBe(StructureAction.Conflict);
        conflict.Items[1].Statements.ShouldBeEmpty();
        conflict.Fingerprint.ShouldNotBe(plan.Fingerprint);
    }

    [Fact]
    public void CustomTable_HasCommonTimestampAndOptionalQualityColumns()
    {
        var temperature = new Variable { Name = "Temperatura", DataType = DataType.Float32 };
        var state = new Variable { Name = "Estado", DataType = DataType.Boolean };
        var table = new StorageTable
        {
            Name = "Forno 01", TableName = "Forno01", IncludeQualityColumns = true,
            Columns = [new(temperature.Id, "Temperatura"), new(state.Id, "Estado")],
        };
        var variables = new Dictionary<Guid, Variable> { [temperature.Id] = temperature, [state.Id] = state };
        var spec = TableSpecs.Custom(table, variables, local: false);
        spec.Columns.Select(c => c.Name).ShouldBe(["RecordId", "DateTimeUTC", "Temperatura", "Temperatura_Quality", "Estado", "Estado_Quality"]);
        spec.Columns.Single(c => c.Name == "Estado").Kind.ShouldBe(ColumnKind.Boolean);
        SqlServerDialect.Instance.CreateTable("dbo", spec)[0].ShouldContain("PRIMARY KEY NONCLUSTERED ([RecordId])");
        MySqlDialect.Instance.CreateTable(null, spec)[0].ShouldEndWith("ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
        TableSpecs.Custom(table, variables, local: true).Columns[0].Kind.ShouldBe(ColumnKind.AutoKey);
    }
}
