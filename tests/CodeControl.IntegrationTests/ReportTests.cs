using System.Text;
using CodeControl.Application.Devices;
using CodeControl.Application.Reports;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Reports;
using CodeControl.Core.Simulation;
using CodeControl.Core.Users;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Historian.Local;
using CodeControl.Reporting;
using CodeControl.Runtime.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeControl.IntegrationTests;

/// <summary>Relatórios programados (etapa 8): geração PDF/CSV pelo histórico real, agendador e permissões.</summary>
public sealed class ReportTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;
    private Variable _temperature = null!;
    private Variable _pump = null!;

    private string ReportsDir => Path.Combine(_env.Root, "reports");

    private ReportEngine Engine => _env.Get<ReportEngine>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create(configure: s => s.AddReporting(new ReportOptions { Directory = Path.Combine(Path.GetTempPath(), "unused") }));
        // A pasta real fica dentro do diretório do teste (a opção acima é substituída para cada ambiente).
        _env.Get<ReportOptions>().Directory = ReportsDir;
        await _env.SignInAdminAsync();

        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice("Forno 1"))).Value;
        var temperature = TestEnvironment.SimulatedVariable(device.Id, "Temperatura", new SimulatorSignalSettings(SimulatorSignalType.Constant, 1, 1, 1));
        temperature.StoreHistory = true;
        temperature.StorageIntervalMs = 1000;
        temperature.Decimals = 1;
        var createdTemperature = await _env.Get<VariableService>().CreateAsync(temperature);
        createdTemperature.IsSuccess.ShouldBeTrue(createdTemperature.ErrorMessage);
        _temperature = createdTemperature.Value;
        var pump = TestEnvironment.SimulatedVariable(device.Id, "Bomba", new SimulatorSignalSettings(SimulatorSignalType.Constant, 1, 1, 1));
        pump.DataType = DataType.Boolean;
        pump.Unit = null;
        pump.StoreHistory = true;
        pump.StorageIntervalMs = 1000;
        _pump = (await _env.Get<VariableService>().CreateAsync(pump)).Value;

        // 50 minutos de histórico até agora: temperatura sobe de 100 a 149, bomba ligada na segunda metade.
        var history = _env.Get<StorageRuntimeService>().History;
        history.Initialize();
        history.SyncVariables([
            new VariableMeta(_temperature.Id, device.Id, device.Name, _temperature.Name, null, DataType.Float32, "°C"),
            new VariableMeta(_pump.Id, device.Id, device.Name, _pump.Name, null, DataType.Boolean, null),
        ]);
        var now = DateTimeOffset.UtcNow;
        var records = new List<HistoryRecord>();
        for (var i = 0; i < 50; i++)
        {
            var t = now.AddMinutes(-50 + i);
            records.Add(new HistoryRecord(Guid.NewGuid(), _temperature.Id, t, VariableValue.FromNumber(100 + i), DataQuality.Good));
            records.Add(new HistoryRecord(Guid.NewGuid(), _pump.Id, t, VariableValue.FromBoolean(i >= 25), DataQuality.Good));
        }

        history.Insert(records, id => id == _pump.Id ? DataType.Boolean : DataType.Float32).Written.ShouldBe(100);
        await Engine.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.StopAsync(CancellationToken.None);
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    private ReportDefinition Report(string name, ReportFormat format, ReportScheduleKind schedule = ReportScheduleKind.Manual) => new()
    {
        Name = name,
        VariableIds = [_temperature.Id, _pump.Id],
        Period = ReportPeriod.LastHour,
        Format = format,
        IntervalMinutes = 10,
        Schedule = schedule,
    };

    [Fact]
    public async Task RunNow_GeneratesPdfAndCsv_FromLocalHistory_AndRecordsTheRun()
    {
        var service = _env.Get<ReportService>();
        var pdf = (await service.SaveAsync(Report("Turno do forno", ReportFormat.Pdf))).Value;
        var csv = (await service.SaveAsync(Report("Planilha do forno", ReportFormat.Csv))).Value;

        var run = (await service.RunNowAsync(pdf.Id)).Value;
        run.Success.ShouldBeTrue(run.Error);
        run.Trigger.ShouldStartWith("Manual (admin)");
        run.FilePath.ShouldNotBeNull();
        Path.GetFullPath(run.FilePath).ShouldStartWith(Path.GetFullPath(ReportsDir));
        var bytes = await File.ReadAllBytesAsync(run.FilePath);
        Encoding.ASCII.GetString(bytes, 0, 5).ShouldBe("%PDF-");
        run.FileBytes.ShouldBe(bytes.Length);
        (run.To - run.From).ShouldBe(TimeSpan.FromHours(1));

        var csvRun = (await service.RunNowAsync(csv.Id)).Value;
        csvRun.Success.ShouldBeTrue(csvRun.Error);
        var lines = await File.ReadAllLinesAsync(csvRun.FilePath!);
        lines[0].ShouldContain("Forno 1 / Temperatura (°C)");
        lines[0].ShouldContain("Forno 1 / Bomba");
        lines.Length.ShouldBeInRange(6, 8); // 50 min de dados em intervalos de 10 min (+ cabeçalho)

        var runs = await service.GetRunsAsync();
        runs.Count.ShouldBe(2);
        runs[0].Id.ShouldBe(csvRun.Id);
        var status = await service.GetStatusAsync();
        status.Running.ShouldBeTrue();
        status.Schedules.Single(s => s.ReportId == pdf.Id).LastSuccess.ShouldBe(true);
        status.Schedules.Single(s => s.ReportId == pdf.Id).NextRun.ShouldBeNull(); // só manual

        var audit = await _env.Get<IAuditRepository>().ListRecentAsync(50);
        audit.ShouldContain(a => a.Action == "Gerar relatório" && a.Details!.Contains("Turno do forno"));
    }

    [Fact]
    public async Task Scheduler_CatchesUpMissedRuns_OnlyTheMostRecent_AndNeverTwice()
    {
        // Diário, 1 minuto atrás; cadastrado há 5 dias e nunca gerado (ex.: serviço parado): refaz só as 3 últimas.
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddMinutes(-1), TimeZoneInfo.Local);
        var report = Report("Diário", ReportFormat.Csv, ReportScheduleKind.Daily);
        report.Time = local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        report.CreatedAt = report.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-5).AddMinutes(-5);
        await _env.Get<IReportRepository>().AddAsync(report);

        // O laço do motor também está rodando e pode atender parte das gerações: o que importa é o total (3, nunca 4).
        (await Engine.CheckScheduleAsync(CancellationToken.None)).ShouldBeInRange(0, 3);
        (await Engine.CheckScheduleAsync(CancellationToken.None)).ShouldBe(0);

        var runs = await Engine.GetRunsAsync(10);
        runs.Count.ShouldBe(3);
        runs.ShouldAllBe(r => r.Success);
        runs.Select(r => r.FilePath).Distinct().Count().ShouldBe(3);
        runs.Count(r => r.Trigger == "Programado (atrasado)").ShouldBe(2);
        (await Engine.GetStatusAsync()).Schedules.Single().NextRun.ShouldNotBeNull();
    }

    [Fact]
    public async Task Validation_AndPermissions_AreEnforced_InTheServiceAndOverThePipe()
    {
        var service = _env.Get<ReportService>();
        var invalid = Report("", ReportFormat.Pdf);
        invalid.VariableIds = [];
        (await service.SaveAsync(invalid)).IsFailure.ShouldBeTrue();

        var noHistory = TestEnvironment.SimulatedVariable(_temperature.DeviceId, "Sem histórico");
        var created = (await _env.Get<VariableService>().CreateAsync(noHistory)).Value;
        var bad = Report("Sem histórico", ReportFormat.Pdf);
        bad.VariableIds = [created.Id];
        (await service.SaveAsync(bad)).ErrorMessage!.ShouldContain("não grava histórico");

        // O motor do pipe pede "Exportar dados" para gerar agora; o visualizador não tem.
        var report = (await service.SaveAsync(Report("Pipe", ReportFormat.Csv))).Value;
        var request = new RuntimeRequest(RuntimeProtocol.Version, 1, RuntimeCommand.Reports, Reports: new ReportRequest(ReportOperation.RunNow, report.Id));
        PipeAuthorizer.Required(request).ShouldBe(Permission.ExportData);
        PipeAuthorizer.Required(request with { Reports = new ReportRequest(ReportOperation.Runs) }).ShouldBeNull();
        RolePermissions.Of(UserRole.Viewer).ShouldNotContain(Permission.ExportData);
        RolePermissions.Of(UserRole.Engineer).ShouldContain(Permission.ManageReports);
        RolePermissions.Of(UserRole.Operator).ShouldNotContain(Permission.ManageReports);

        var response = await ReportRequestDispatcher.DispatchAsync(Engine, request.Reports!, "admin", CancellationToken.None);
        response.Run!.Success.ShouldBeTrue(response.Run.Error);
    }
}
