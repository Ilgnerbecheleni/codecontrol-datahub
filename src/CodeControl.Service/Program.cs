using CodeControl.Infrastructure;
using CodeControl.Infrastructure.Logging;
using CodeControl.Infrastructure.Paths;
using CodeControl.Runtime;
using CodeControl.Storage;
using CodeControl.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

// CodeControl DataHub - serviço de aquisição.
// Desenvolvimento: `dotnet run --project src/CodeControl.Service` (modo console, Ctrl+C para parar).
// Produção: registrado como Windows Service (etapa 2 traz instalação e comunicação por Named Pipes).
var paths = AppPaths.Resolve(args);
Log.Logger = LoggingSetup.Create(paths.Logs, "service", memorySink: null);

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(o => o.ServiceName = "CodeControl DataHub");
    builder.Services.AddSerilog();
    builder.Services.AddInfrastructure(paths);
    builder.Services.AddConfigStorage(paths.ConfigDatabase);
    builder.Services.AddRuntime(o =>
    {
        o.AutoStart = true;
        o.HostDescription = "Serviço";
    });

    using var host = builder.Build();
    host.Services.GetRequiredService<ConfigDatabaseMigrator>().Migrate();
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
