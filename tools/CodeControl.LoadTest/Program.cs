using System.Diagnostics;
using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Storage;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Infrastructure;
using CodeControl.Infrastructure.Paths;
using CodeControl.Runtime;
using CodeControl.Runtime.Engine;
using CodeControl.Storage;
using CodeControl.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;

// Uso: CodeControl.LoadTest [--variables 1000] [--devices 10] [--minutes 2] [--interval-ms 500] [--storage-ms 1000] [--dir <pasta>] [--csv <arquivo>]
var o = Args(args);
int variables = Int(o, "variables", 1000), devices = Int(o, "devices", 10), intervalMs = Int(o, "interval-ms", 500), storageMs = Int(o, "storage-ms", 1000);
var minutes = double.Parse(o.GetValueOrDefault("minutes", "2"), CultureInfo.InvariantCulture);
var root = o.GetValueOrDefault("dir") ?? Path.Combine(Path.GetTempPath(), "ccdh-loadtest", Guid.NewGuid().ToString("N"));
var csvPath = o.GetValueOrDefault("csv") ?? Path.Combine(root, "loadtest.csv");
var inv = CultureInfo.InvariantCulture;

var paths = new AppPaths(root);
paths.EnsureCreated();
var services = new ServiceCollection();
services.AddLogging();
services.AddInfrastructure(paths, passwordIterations: 1_000);
services.AddConfigStorage(paths.ConfigDatabase);
services.AddRuntime();
services.AddHistorian(new HistorianOptions { HistoryDirectory = paths.History, BufferDirectory = paths.Buffer });
await using var provider = services.BuildServiceProvider();
provider.GetRequiredService<ConfigDatabaseMigrator>().Migrate();

// Cadastro: N dispositivos simulados, variáveis repartidas, todas gravando histórico periódico.
var deviceRepo = provider.GetRequiredService<IDeviceRepository>();
var variableRepo = provider.GetRequiredService<IVariableRepository>();
var now = DateTimeOffset.UtcNow;
var storage = new VariableStorageSettings { Policy = StoragePolicy.Periodic, RetentionDays = 1 }.Write();
for (var d = 0; d < devices; d++)
{
    var device = new Device { Name = $"Carga {d + 1:D2}", Protocol = ProtocolType.Simulator, PollingIntervalMs = intervalMs, ReconnectIntervalMs = 1000, TimeoutMs = 1000, CreatedAt = now, UpdatedAt = now };
    await deviceRepo.AddAsync(device);
    for (var v = d; v < variables; v += devices)
    {
        await variableRepo.AddAsync(new Variable
        {
            DeviceId = device.Id,
            Name = $"V{v + 1:D5}",
            DataType = DataType.Float64,
            Simulation = new SimulatorSignalSettings((SimulatorSignalType)(v % 3), 0, 100, 30 + (v % 60)),
            StoreHistory = true,
            StorageIntervalMs = storageMs,
            StorageSettingsJson = storage,
            CreatedAt = now,
            UpdatedAt = now,
        });
    }
}

var engine = provider.GetRequiredService<AcquisitionEngine>();
var historian = provider.GetRequiredService<StorageRuntimeService>();
await historian.StartAsync(CancellationToken.None);
await engine.ReloadConfigurationAsync();
await engine.StartAsync();
Console.WriteLine($"Carga: {variables} variáveis em {devices} dispositivos, leitura a cada {intervalMs} ms, histórico a cada {storageMs} ms, {minutes} min. Dados em {root}");

var lines = new List<string> { "segundos;leituras_s;variaveis_good;fila;descartes_motor;gravados;gravados_s;descartes_historico;memoria_mb;heap_mb;cpu_pct" };
var process = Process.GetCurrentProcess();
var sw = Stopwatch.StartNew();
var lastCpu = process.TotalProcessorTime;
var lastT = sw.Elapsed;
double? warmMemory = null;
double peakMemory = 0;
var failures = new List<string>();
var end = TimeSpan.FromMinutes(minutes);
var sample = TimeSpan.FromSeconds(Math.Clamp(minutes * 60 / 30, 5, 60));
while (sw.Elapsed < end)
{
    await Task.Delay(sample);
    var stats = engine.GetStatistics();
    var good = engine.GetVariableSnapshots().Count(s => s.Quality == CodeControl.Core.Values.DataQuality.Good);
    var local = (await historian.GetStatusAsync()).Local;
    process.Refresh();
    var cpu = process.TotalProcessorTime;
    var elapsed = sw.Elapsed;
    var cpuPct = (cpu - lastCpu).TotalMilliseconds / (elapsed - lastT).TotalMilliseconds / Environment.ProcessorCount * 100;
    (lastCpu, lastT) = (cpu, elapsed);
    var memory = process.WorkingSet64 / 1024.0 / 1024.0;
    var heap = GC.GetTotalMemory(forceFullCollection: true) / 1024.0 / 1024.0; // vivo de verdade, sem lixo ainda não coletado
    peakMemory = Math.Max(peakMemory, heap);
    if (warmMemory is null && elapsed > TimeSpan.FromSeconds(Math.Min(60, end.TotalSeconds / 3)))
    {
        warmMemory = heap;
    }

    lines.Add(string.Join(';', ((int)elapsed.TotalSeconds).ToString(inv), stats.ReadsPerSecond.ToString("0", inv), good.ToString(inv), stats.QueueLength.ToString(inv),
        stats.DroppedSamples.ToString(inv), local.RecordsWritten.ToString(inv), local.RecordsPerSecond.ToString("0", inv), local.DroppedSamples.ToString(inv),
        memory.ToString("0.0", inv), heap.ToString("0.0", inv), cpuPct.ToString("0.0", inv)));
    Console.WriteLine($"{elapsed:hh\\:mm\\:ss}  {stats.ReadsPerSecond,7:0} leituras/s  GOOD {good,5}/{variables}  fila {stats.QueueLength,5}  gravados {local.RecordsWritten,9} ({local.RecordsPerSecond:0}/s)  descartes {stats.DroppedSamples}/{local.DroppedSamples}  memória {memory:0} MB (gerenciada {heap:0} MB)  CPU {cpuPct:0.0}%");
}

var final = engine.GetStatistics();
var finalGood = engine.GetVariableSnapshots().Count(s => s.Quality == CodeControl.Core.Values.DataQuality.Good);
var finalLocal = (await historian.GetStatusAsync()).Local;
await engine.StopAsync();
await historian.StopAsync(CancellationToken.None);
process.Refresh();
File.WriteAllLines(csvPath, lines);

// Critérios: todas as variáveis GOOD, nada descartado, gravação acompanhando, memória estável depois do aquecimento.
var expectedReads = variables * 1000.0 / intervalMs;
if (finalGood < variables)
{
    failures.Add($"{variables - finalGood} variável(is) não estavam GOOD no fim.");
}

if (final.ReadsPerSecond < expectedReads * 0.8)
{
    failures.Add($"Leituras/s {final.ReadsPerSecond:0} abaixo de 80% do esperado ({expectedReads:0}).");
}

if (final.DroppedSamples > 0 || finalLocal.DroppedSamples > 0)
{
    failures.Add($"Amostras descartadas: motor {final.DroppedSamples}, histórico {finalLocal.DroppedSamples}.");
}

var expectedWritten = variables * (end.TotalSeconds - 10) * 1000.0 / storageMs;
if (finalLocal.RecordsWritten < expectedWritten * 0.8)
{
    failures.Add($"Gravados {finalLocal.RecordsWritten} registros, abaixo de 80% do esperado ({expectedWritten:0}).");
}

if (warmMemory is { } warm && peakMemory > (warm * 1.3) + 20)
{
    failures.Add($"Memória gerenciada (após coleta) subiu de {warm:0} MB depois do aquecimento para {peakMemory:0} MB.");
}

Console.WriteLine($"Resultado: {final.ReadsPerSecond:0} leituras/s, {finalLocal.RecordsWritten} registros gravados, memória gerenciada máxima {peakMemory:0} MB. CSV: {csvPath}");
foreach (var failure in failures)
{
    Console.Error.WriteLine("FALHA: " + failure);
}

Console.WriteLine(failures.Count == 0 ? "APROVADO" : "REPROVADO");
if (!o.ContainsKey("dir") && failures.Count == 0)
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try
    {
        Directory.Delete(root, true);
    }
    catch (IOException)
    {
        // pasta temporária; o sistema limpa depois
    }
}

return failures.Count == 0 ? 0 : 1;

static Dictionary<string, string> Args(string[] args)
{
    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i + 1 < args.Length; i += 2)
    {
        d[args[i].TrimStart('-')] = args[i + 1];
    }

    return d;
}

static int Int(Dictionary<string, string> o, string key, int fallback) =>
    o.TryGetValue(key, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;
