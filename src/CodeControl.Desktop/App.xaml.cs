using System.IO;
using System.Windows;
using System.Windows.Threading;
using CodeControl.Alarms;
using CodeControl.Application;
using CodeControl.Application.Configuration;
using CodeControl.Contracts;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Mqtt;
using CodeControl.Desktop.ViewModels.Storage;
using CodeControl.Desktop.Views;
using CodeControl.Application.Security;
using CodeControl.Historian;
using CodeControl.Infrastructure;
using CodeControl.Infrastructure.Ipc;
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
using Microsoft.Extensions.Logging;
using Serilog;

namespace CodeControl.Desktop;

/// <summary>
/// Ponto de entrada. Monta o Generic Host (DI, logs, hosted services) e conduz o fluxo:
/// primeira execução/login → janela principal → logout ou encerramento.
/// Na etapa 1 o motor de aquisição roda neste processo; a interface nunca fala com equipamentos:
/// ela usa apenas <see cref="IRuntimeClient"/>, que na etapa 2 passa a ser atendido pelo serviço via Named Pipes.
/// </summary>
public partial class App
{
    private IHost? _host;
    private MainWindow? _mainWindow;
    private SmokeTest? _smokeTest;

    public IServiceProvider Services => _host?.Services ?? throw new InvalidOperationException("Host não iniciado.");

    private const string WindowsServiceName = "CodeControlDataHub";

    /// <summary>O serviço existe no Windows? (chave do Gerenciador de Serviços; sem dependência nova.)</summary>
    private static bool IsWindowsServiceInstalled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{WindowsServiceName}");
            return key is not null;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnStartup(e);
        var smokeTest = _smokeTest = SmokeTest.TryParse(e.Args);

        try
        {
            // 1) Onde está o motor? Procura o serviço do Windows; sem ele, usa o motor integrado.
            var selection = RuntimeSelection.Parse(e.Args);
            var server = selection.Mode == RuntimeMode.Embedded ? null : await PipeRuntimeClient.ProbeAsync(selection.PipeName, TimeSpan.FromSeconds(1.5));
            var useService = server is not null || selection.Mode == RuntimeMode.Service;

            // 2) Mesma pasta de dados do serviço (o cadastro é compartilhado), salvo se o usuário indicou outra.
            var explicitDataDir = e.Args.Contains("--data-dir") || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(AppPaths.EnvironmentVariable));
            var paths = smokeTest?.Paths
                        ?? (!explicitDataDir && server is { DataDirectory.Length: > 0 } ? new AppPaths(server.DataDirectory) : AppPaths.Resolve(e.Args));
            var memorySink = new InMemoryLogSink();
            Log.Logger = LoggingSetup.Create(paths.Logs, "desktop", memorySink, debug: e.Args.Contains("--debug"));

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += (_, args) => Log.Error(args.Exception, "Exceção não observada em tarefa assíncrona.");

            var serviceInstalled = !useService && selection.Mode != RuntimeMode.Embedded && IsWindowsServiceInstalled();
            var description = useService ? null
                : selection.Mode == RuntimeMode.Embedded ? "Integrado à interface"
                : serviceInstalled ? "Integrado à interface (serviço instalado, mas não respondeu)"
                : "Integrado à interface (serviço não instalado)";
            _host = BuildHost(e.Args, paths, memorySink, smokeTest is null ? LayoutStore.DefaultPath : Path.Combine(paths.Root, "layout.json"), useService ? selection.PipeName : null, description);

            await Task.Run(() => _host.Services.GetRequiredService<ConfigDatabaseMigrator>().Migrate());
            await _host.StartAsync();
            if (_host.Services.GetService<PipeRuntimeClient>() is { } client)
            {
                await client.ConnectAsync();
            }

            if (description is not null && selection.Mode != RuntimeMode.Embedded)
            {
                Log.Warning(
                    serviceInstalled
                        ? "O serviço '{Service}' está instalado, mas não respondeu: a interface usa o motor integrado (a aquisição para quando ela fecha). Veja em services.msc se ele está parado e o log do serviço em {Logs}."
                        : "O serviço '{Service}' não está instalado: a interface usa o motor integrado (a aquisição para quando ela fecha). Para aquisição contínua, rode o Instalar.cmd do pacote.",
                    WindowsServiceName,
                    paths.Logs);
            }

            Log.Information(
                useService ? "Motor de aquisição: serviço do Windows (pipe {Pipe})." : "Motor de aquisição: integrado à interface (pipe {Pipe} sem resposta ou modo integrado).",
                selection.PipeName);

            var notifier = _host.Services.GetRequiredService<IConfigurationChangeNotifier>();
            var runtime = _host.Services.GetRequiredService<IRuntimeClient>();
            notifier.Changed += async (_, _) =>
            {
                try
                {
                    await runtime.ReloadConfigurationAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Falha ao recarregar o cadastro no motor de aquisição.");
                }
            };

            var layout = _host.Services.GetRequiredService<LayoutStore>().Load();
            _host.Services.GetRequiredService<ThemeService>().Apply(layout.Theme);
            Log.Information("{Product} {Version} iniciado. Dados em {DataDir}.", AppInfo.ProductName, AppInfo.Version, paths.Root);

            if (smokeTest is not null)
            {
                var exitCode = await smokeTest.RunAsync(this, _host.Services);
                smokeTest.Dispose();
                await ShutdownAsync(exitCode);
                return;
            }

            await ShowLoginAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Falha ao iniciar o CodeControl DataHub.");
            if (smokeTest is not null)
            {
                Console.Error.WriteLine(ex);
                await ShutdownAsync(1);
                return;
            }

            MessageBox.Show(
                $"Não foi possível iniciar o CodeControl DataHub.\n\n{ex.Message}\n\nDetalhes foram gravados no log.",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            await ShutdownAsync(1);
        }
    }

    private static IHost BuildHost(string[] args, AppPaths paths, InMemoryLogSink memorySink, string layoutFile, string? servicePipe, string? embeddedDescription)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSerilog();
        builder.Services.AddInfrastructure(paths);
#if DEBUG
        // Compilação de desenvolvimento: todos os recursos liberados (seção 30).
            builder.Services.AddSingleton(new CodeControl.Infrastructure.Licensing.LicenseOptions { DevelopmentMode = true });
#endif
        builder.Services.AddConfigStorage(paths.ConfigDatabase);
        builder.Services.AddApplication();
        if (servicePipe is not null)
        {
            // Motor no serviço: a interface só tem o cliente do pipe (nenhum driver de comunicação ativo aqui).
            builder.Services.AddSingleton(sp => new PipeRuntimeClient(
                new PipeRuntimeClientOptions
                {
                    PipeName = servicePipe,
                    CurrentUser = () => sp.GetRequiredService<IUserSession>().Current?.UserName,
                },
                sp.GetRequiredService<ILogger<PipeRuntimeClient>>()));
            builder.Services.AddSingleton<IRuntimeClient>(sp => sp.GetRequiredService<PipeRuntimeClient>());
            builder.Services.AddSingleton<ILogFeed>(sp => new CompositeLogFeed(memorySink, sp.GetRequiredService<PipeRuntimeClient>()));
            builder.Services.AddProtocolCatalog();
            builder.Services.AddModbus();
            builder.Services.AddRockwellProtocolCatalog();
            builder.Services.AddMqttProtocolCatalog();
            builder.Services.AddSingleton<IMqttRuntime>(sp => new PipeMqttRuntime(sp.GetRequiredService<PipeRuntimeClient>()));
            builder.Services.AddSingleton<IStorageRuntime>(sp => new PipeStorageRuntime(sp.GetRequiredService<PipeRuntimeClient>()));
            builder.Services.AddSingleton<IAlarmRuntime>(sp => new PipeAlarmRuntime(sp.GetRequiredService<PipeRuntimeClient>()));
            builder.Services.AddSingleton<IReportRuntime>(sp => new PipeReportRuntime(sp.GetRequiredService<PipeRuntimeClient>()));
            builder.Services.AddSingleton<CodeControl.Core.Licensing.ILicenseProvider>(sp => new PipeLicenseProvider(sp.GetRequiredService<PipeRuntimeClient>()));
        }
        else
        {
            builder.Services.AddSingleton<ILogFeed>(memorySink);
            builder.Services.AddRuntime(o =>
            {
                o.HostDescription = embeddedDescription ?? "Integrado à interface";
                o.CalculationStateFile = System.IO.Path.Combine(paths.Root, "calculated-state.json");
            });
            builder.Services.AddModbus();
            builder.Services.AddRockwell();
            builder.Services.AddMqtt();
            builder.Services.AddHistorian(new HistorianOptions { HistoryDirectory = paths.History, BufferDirectory = paths.Buffer });
            builder.Services.AddAlarms(new CodeControl.Alarms.AlarmOptions { Directory = paths.Alarms });
            CodeControl.Reporting.DependencyInjection.AddReporting(builder.Services, new CodeControl.Reporting.ReportOptions { Directory = paths.Reports });
        }

        builder.Services.AddSingleton<ThemeService>();
        builder.Services.AddSingleton(sp => new LayoutStore(sp.GetRequiredService<ILogger<LayoutStore>>(), layoutFile));
        builder.Services.AddSingleton<RuntimeTrend>();
        builder.Services.AddSingleton<IDialogService, DialogService>();
        builder.Services.AddSingleton<INavigatorAccessor, NavigatorAccessor>();
        builder.Services.AddSingleton<LogPanelViewModel>();
        builder.Services.AddTransient<LoginViewModel>();
        builder.Services.AddTransient<ShellViewModel>();
        builder.Services.AddTransient<DashboardViewModel>();
        builder.Services.AddTransient<DevicesViewModel>();
        builder.Services.AddTransient<VariablesViewModel>();
        builder.Services.AddTransient<MonitoringViewModel>();
        builder.Services.AddTransient<DiagnosticsViewModel>();
        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<DeviceEditorViewModel>();
        builder.Services.AddTransient<VariableEditorViewModel>();
        builder.Services.AddTransient<WriteValueViewModel>();
        builder.Services.AddTransient<MqttBrokerViewModel>();
        builder.Services.AddTransient<MqttExplorerViewModel>();
        builder.Services.AddTransient<CommunicationViewModel>();
        builder.Services.AddTransient<MqttConnectionEditorViewModel>();
        builder.Services.AddTransient<MqttPublicationEditorViewModel>();
        builder.Services.AddTransient<MqttBrokerUserEditorViewModel>();
        builder.Services.AddTransient<MqttImportViewModel>();
        builder.Services.AddTransient<DatabaseViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.History.HistoryViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Dashboards.DashboardsViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Alarms.AlarmsViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Users.UsersViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Reports.ReportsViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Licensing.LicensingViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Reports.ReportEditorViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Users.LockViewModel>();
        builder.Services.AddSingleton<SessionLockService>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Users.UserEditorViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Users.UserGroupEditorViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Users.PasswordEditorViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Alarms.NotificationsViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Alarms.AlarmEditorViewModel>();
        builder.Services.AddTransient<CodeControl.Desktop.ViewModels.Alarms.NotificationGroupEditorViewModel>();
        builder.Services.AddTransient<ExternalDatabaseEditorViewModel>();
        builder.Services.AddTransient<StorageTableEditorViewModel>();
        builder.Services.AddTransient<StructurePlanViewModel>();
        builder.Services.AddTransient<TableBrowserViewModel>();
        return builder.Build();
    }

    internal async Task ShowLoginAsync()
    {
        var vm = Services.GetRequiredService<LoginViewModel>();
        await vm.InitializeAsync();
        var login = new LoginWindow(vm);
        MainWindow = login;
        if (login.ShowDialog() == true)
        {
            if (!await EnsurePasswordChangedAsync())
            {
                await Services.GetRequiredService<AuthService>().LogoutAsync();
                await ShowLoginAsync();
                return;
            }

            ShowMain();
        }
        else
        {
            await ShutdownAsync(0);
        }
    }

    /// <summary>Senha definida pelo administrador: o usuário escolhe a dele antes de entrar (seção 24).</summary>
    private async Task<bool> EnsurePasswordChangedAsync()
    {
        if (Services.GetRequiredService<IUserSession>().Current is not { MustChangePassword: true })
        {
            return true;
        }

        var changed = await Services.GetRequiredService<IDialogService>().EditAsync<CodeControl.Desktop.ViewModels.Users.PasswordEditorViewModel>(vm =>
        {
            vm.Initialize(null, forced: true);
            return Task.CompletedTask;
        }, 520, 500);
        return changed is not null;
    }

    internal MainWindow ShowMain()
    {
        var shell = Services.GetRequiredService<ShellViewModel>();
        Services.GetRequiredService<INavigatorAccessor>().Navigator = shell;
        _mainWindow = new MainWindow(shell, Services.GetRequiredService<LayoutStore>(), Services.GetRequiredService<IDialogService>(), Services.GetRequiredService<IRuntimeClient>());
        var locker = Services.GetRequiredService<SessionLockService>();
        shell.LogoutRequested += async (_, _) =>
        {
            locker.Detach();
            _mainWindow.CloseForLogout();
            await ShowLoginAsync();
        };
        locker.SwitchUserRequested -= OnSwitchUserRequested;
        locker.SwitchUserRequested += OnSwitchUserRequested;
        _ = locker.StartAsync(_mainWindow);
        _mainWindow.ExitRequested += async (_, _) => await ShutdownAsync(0);
        MainWindow = _mainWindow;
        _mainWindow.Show();
        shell.Start();
        return _mainWindow;
    }

    private async void OnSwitchUserRequested(object? sender, EventArgs e)
    {
        await Services.GetRequiredService<AuthService>().LogoutAsync();
        Services.GetRequiredService<SessionLockService>().Detach();
        _mainWindow?.CloseForLogout();
        await ShowLoginAsync();
    }

    internal async Task ShutdownAsync(int exitCode)
    {
        try
        {
            if (_host is not null)
            {
                // Encerramento seguro: o RuntimeHostedService para a aquisição e fecha as conexões.
                await _host.StopAsync(TimeSpan.FromSeconds(10));
                if (_host is IAsyncDisposable asyncHost)
                {
                    await asyncHost.DisposeAsync(); // o cliente do pipe só tem descarte assíncrono
                }
                else
                {
                    _host.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Erro ao encerrar o host.");
        }
        finally
        {
            Log.Information("CodeControl DataHub encerrado.");
            await Log.CloseAndFlushAsync();
            Shutdown(exitCode);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Nunca ocultar: registrar e mostrar. O aplicativo continua rodando (a aquisição segue em background).
        Log.Error(e.Exception, "Erro não tratado na interface.");
        e.Handled = true;
        if (_smokeTest is not null)
        {
            // Sem janela modal no teste automatizado: o erro entra no relatório e o teste falha.
            _smokeTest.RecordFailure($"Exceção não tratada na interface: {e.Exception}");
            return;
        }

        MessageBox.Show(
            $"Ocorreu um erro inesperado na interface:\n\n{e.Exception.Message}\n\nO erro foi registrado no log. A aquisição continua em execução.",
            AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
