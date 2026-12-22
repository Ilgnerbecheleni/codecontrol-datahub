using CodeControl.Alarms;
using CodeControl.Api;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Historian;
using CodeControl.Reporting;
using CodeControl.Infrastructure;
using CodeControl.Infrastructure.Logging;
using CodeControl.Infrastructure.Paths;
using CodeControl.Protocols.Modbus;
using CodeControl.Protocols.Rockwell;
using CodeControl.Protocols.Mqtt;
using CodeControl.Runtime;
using CodeControl.Storage;
using CodeControl.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

// CodeControl DataHub - serviço de aquisição (hospeda o motor e atende a interface por Named Pipes).
// Desenvolvimento: `dotnet run --project src/CodeControl.Service` (modo console, Ctrl+C para parar).
// Produção: instalado como serviço do Windows por scripts/install-service.ps1, ou como serviço systemd num
// gateway Linux por scripts/linux/install-gateway.sh.
// Argumentos: --data-dir <pasta>  --pipe-name <nome>  --debug
var paths = AppPaths.Resolve(args);
var memorySink = new InMemoryLogSink();
Log.Logger = LoggingSetup.Create(paths.Logs, "service", memorySink, debug: args.Contains("--debug"));

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(o => o.ServiceName = "CodeControlDataHub");

    // Gateway Linux (etapa 10): integra com o systemd (Type=notify, logs no journal). Sem efeito fora do systemd.
    builder.Services.AddSystemd();
    builder.Services.AddSerilog();
    builder.Services.AddSingleton<ILogFeed>(memorySink);
    builder.Services.AddInfrastructure(paths);
#if DEBUG
    // Compilação de desenvolvimento: todos os recursos liberados (seção 30).
    builder.Services.AddSingleton(new CodeControl.Infrastructure.Licensing.LicenseOptions { DevelopmentMode = true });
#endif
    builder.Services.AddConfigStorage(paths.ConfigDatabase);
    builder.Services.AddRuntime(o =>
    {
        o.AutoStart = true;
        o.RestoreLastState = true;
        o.HostKind = RuntimeHostKind.Service;
        o.HostDescription = OperatingSystem.IsWindows() ? "Serviço do Windows" : "Gateway Linux (systemd)";
        o.CalculationStateFile = Path.Combine(paths.Root, "calculated-state.json");
    });
    builder.Services.AddModbus();
    builder.Services.AddRockwell();
    builder.Services.AddMqtt();
    builder.Services.AddHistorian(new HistorianOptions { HistoryDirectory = paths.History, BufferDirectory = paths.Buffer });
    builder.Services.AddAlarms(new AlarmOptions { Directory = paths.Alarms });
    builder.Services.AddReporting(new ReportOptions { Directory = paths.Reports });
    builder.Services.AddRestApi();
    builder.Services.AddRuntimePipeServer(o =>
    {
        o.PipeName = RuntimeProtocol.ResolvePipeName(args);
        o.DataDirectory = paths.Root;
    });

    using var host = builder.Build();
    host.Services.GetRequiredService<ConfigDatabaseMigrator>().Migrate();
    Log.Information("Serviço CodeControl DataHub iniciando. Dados em {DataDir}.", paths.Root);
    var license = await host.Services.GetRequiredService<CodeControl.Core.Licensing.ILicenseProvider>().GetStatusAsync();
    Log.Information("Licença: {Edition} · {Message} · código desta máquina {MachineCode}.", license.Edition, license.Message, license.MachineCode);
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "O serviço CodeControl DataHub foi encerrado por um erro fatal.");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
