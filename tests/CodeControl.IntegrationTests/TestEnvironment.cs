using CodeControl.Application;
using CodeControl.Application.Security;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Variables;
using CodeControl.Historian;
using CodeControl.Infrastructure;
using CodeControl.Infrastructure.Paths;
using CodeControl.Protocols.Modbus;
using CodeControl.Protocols.Rockwell;
using CodeControl.Protocols.Mqtt;
using CodeControl.Runtime;
using CodeControl.Storage;
using CodeControl.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Monta o mesmo grafo de dependências da aplicação real (exceto a interface WPF), com SQLite em
/// um diretório temporário. Criar um segundo <see cref="TestEnvironment"/> no mesmo diretório
/// simula fechar e abrir o aplicativo.
/// </summary>
public sealed class TestEnvironment : IAsyncDisposable
{
    private TestEnvironment(string root, ServiceProvider provider)
    {
        Root = root;
        Services = provider;
    }

    public string Root { get; }

    public ServiceProvider Services { get; }

    public static TestEnvironment Create(string? root = null, Action<IServiceCollection>? configure = null)
    {
        root ??= Path.Combine(Path.GetTempPath(), "ccdh-tests", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(paths, passwordIterations: 1_000);
        services.AddConfigStorage(paths.ConfigDatabase);
        services.AddApplication();
        services.AddRuntime();
        services.AddModbus();
        services.AddRockwell();
        services.AddMqtt();
        services.AddHistorian(new HistorianOptions { HistoryDirectory = paths.History, BufferDirectory = paths.Buffer, RetentionInterval = TimeSpan.FromHours(1) });
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ConfigDatabaseMigrator>().Migrate();
        return new TestEnvironment(root, provider);
    }

    public T Get<T>()
        where T : notnull => Services.GetRequiredService<T>();

    public async Task<AuthenticatedUser> SignInAdminAsync()
    {
        var auth = Get<AuthService>();
        if (await auth.IsSetupRequiredAsync())
        {
            return (await auth.CreateInitialAdministratorAsync(new InitialAdminRequest("admin", "Administrador", "Industria2026", "Industria2026"))).Value;
        }

        return (await auth.LoginAsync("admin", "Industria2026")).Value;
    }

    public static Device SimulatedDevice(string name = "Forno 01") => new()
    {
        Name = name,
        Protocol = ProtocolType.Simulator,
        PollingIntervalMs = 100,
        ReconnectIntervalMs = 500,
        TimeoutMs = 1000,
    };

    public static Variable SimulatedVariable(Guid deviceId, string name, SimulatorSignalSettings? signal = null) => new()
    {
        DeviceId = deviceId,
        Name = name,
        DataType = DataType.Float32,
        Unit = "°C",
        Simulation = signal ?? new SimulatorSignalSettings(SimulatorSignalType.Sine, 800, 900, 10),
    };

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    public static void DeleteDirectory(string root)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // arquivo temporário ainda em uso: o SO limpa depois
        }
    }
}

public static class Eventually
{
    /// <summary>Espera uma condição assíncrona (aquisição real em background) com limite de tempo.</summary>
    public static async Task<T> GetAsync<T>(Func<T> probe, Func<T, bool> condition, int timeoutMs = 5000, Func<T, string>? describe = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        T value;
        do
        {
            value = probe();
            if (condition(value))
            {
                return value;
            }

            await Task.Delay(50);
        }
        while (DateTime.UtcNow < deadline);

        throw new TimeoutException($"Condição não atendida em {timeoutMs} ms. Último valor: {(describe is null ? value : describe(value))}");
    }
}
