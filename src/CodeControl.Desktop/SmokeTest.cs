using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodeControl.Application.Devices;
using CodeControl.Application.Security;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.Views;
using CodeControl.Desktop.Views.Dialogs;
using CodeControl.Infrastructure.Paths;
using CodeControl.Runtime.Simulator;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Teste de fumaça da interface real (usado na integração contínua em Windows):
/// <c>CodeControl.DataHub.exe --smoke-test &lt;pasta-de-saída&gt;</c>.
/// <para>
/// Usa uma pasta de dados temporária (nunca toca nos dados do usuário), executa o fluxo da primeira
/// entrega pelos mesmos serviços que a interface usa, abre cada tela, salva capturas PNG e grava
/// <c>report.txt</c>. Falha (código de saída 1) se houver erro de binding, exceção na interface ou
/// se as variáveis simuladas não chegarem à qualidade GOOD.
/// </para>
/// </summary>
internal sealed class SmokeTest : IDisposable
{
    private const string Password = "Smoke2026Teste";
    private readonly List<string> _failures = [];
    private readonly StringBuilder _report = new();
    private readonly BindingErrorListener _bindingErrors = new();

    private SmokeTest(string outputDirectory, string[] args)
    {
        OutputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(OutputDirectory);
        RequireService = args.Contains("--require-service");

        // Com --data-dir (ex.: a mesma pasta do serviço instalado no CI) usa essa pasta, que deve estar vazia.
        if (args.Contains("--data-dir"))
        {
            Paths = AppPaths.Resolve(args);
        }
        else
        {
            Paths = new AppPaths(Path.Combine(Path.GetTempPath(), "codecontrol-smoke", Guid.NewGuid().ToString("N")));
            Paths.EnsureCreated();
        }
    }

    /// <summary>Falha se a interface não estiver usando o motor do serviço do Windows.</summary>
    public bool RequireService { get; }

    public AppPaths Paths { get; }

    public string OutputDirectory { get; }

    public static SmokeTest? TryParse(string[] args)
    {
        var index = Array.IndexOf(args, "--smoke-test");
        if (index < 0)
        {
            return null;
        }

        var output = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1]
            : Path.Combine(Environment.CurrentDirectory, "smoke-output");
        return new SmokeTest(output, args);
    }

    public void Dispose()
    {
        PresentationTraceSources.DataBindingSource.Listeners.Remove(_bindingErrors);
        _bindingErrors.Dispose();
    }

    public void RecordFailure(string message)
    {
        _failures.Add(message);
        Log(" FALHA: " + message);
    }

    public async Task<int> RunAsync(App app, IServiceProvider services)
    {
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(_bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        var watch = Stopwatch.StartNew();
        Log($"CodeControl DataHub {AppInfo.Version} — teste de fumaça");
        Log($"Dados temporários: {Paths.Root}");

        try
        {
            await RunStepsAsync(app, services);
        }
        catch (Exception ex)
        {
            RecordFailure($"Exceção no teste: {ex}");
        }

        foreach (var error in _bindingErrors.Errors.Distinct())
        {
            RecordFailure("Binding: " + error);
        }

        Log($"Duração: {watch.Elapsed.TotalSeconds:N1} s");
        Log(_failures.Count == 0 ? "RESULTADO: SUCESSO" : $"RESULTADO: {_failures.Count} FALHA(S)");
        await File.WriteAllTextAsync(Path.Combine(OutputDirectory, "report.txt"), _report.ToString());
        return _failures.Count == 0 ? 0 : 1;
    }

    private async Task RunStepsAsync(App app, IServiceProvider services)
    {
        var auth = services.GetRequiredService<AuthService>();
        var theme = services.GetRequiredService<ThemeService>();

        // 1) Primeira execução: tela de criação do administrador.
        Check(await auth.IsSetupRequiredAsync(), "Banco novo deve pedir a criação do administrador.");
        await CaptureLoginAsync(services, "01-primeiro-acesso.png");

        // 2) Cria o administrador (mesmo serviço usado pela tela) e faz login.
        var admin = await auth.CreateInitialAdministratorAsync(new InitialAdminRequest("admin", "Administrador do Sistema", Password, Password));
        Check(admin.IsSuccess, "Criar administrador: " + admin.ErrorMessage);
        await auth.LogoutAsync();
        var wrong = await auth.LoginAsync("admin", "senha-errada-1");
        Check(wrong.IsFailure, "Login com senha errada deve falhar.");
        await CaptureLoginAsync(services, "02-login.png");
        var login = await auth.LoginAsync("admin", Password);
        Check(login.IsSuccess, "Login: " + login.ErrorMessage);
        Log("Administrador criado e autenticado.");

        // 3) Cadastro pelo serviço de aplicação (mesmas validações dos formulários).
        await SeedAsync(services);

        // 4) Aquisição simulada (no serviço do Windows, quando conectado).
        var runtime = services.GetRequiredService<IRuntimeClient>();
        var connection = runtime.GetConnectionInfo();
        Log($"Motor: {runtime.HostKind} — {runtime.HostDescription} (conectado: {connection.IsConnected}, processo {connection.ServerProcessId}, endpoint {connection.Endpoint})");
        Check(!RequireService || (runtime.HostKind == RuntimeHostKind.Service && connection.IsConnected),
            "Esperado o motor no serviço do Windows (--require-service), mas a interface não está conectada a ele.");
        Check(!RequireService || connection.ServerProcessId != Environment.ProcessId, "O motor deveria rodar em outro processo (o serviço).");
        await runtime.StartAsync();
        var good = await WaitAsync(() => runtime.GetVariableSnapshots().Count(s => s.Quality == DataQuality.Good) >= 8, TimeSpan.FromSeconds(20));
        Check(good, "As variáveis simuladas deveriam chegar à qualidade GOOD.");
        Log($"Aquisição: {runtime.GetVariableSnapshots().Count(s => s.Quality == DataQuality.Good)} variáveis GOOD.");

        // 5) Janela principal e cada tela.
        var window = app.ShowMain();
        window.WindowState = WindowState.Normal;
        window.Left = 0;
        window.Top = 0;
        window.Width = 1440;
        window.Height = 900;
        var shell = (ShellViewModel)window.DataContext;
        await Task.Delay(2500); // alguns ciclos do gráfico de tendência

        string[] pages = ["overview", "devices", "variables", "monitoring", "diagnostics", "settings", "communication"];
        for (var i = 0; i < pages.Length; i++)
        {
            shell.Open(pages[i]);
            await Task.Delay(1500);
            await CaptureAsync(window, $"{10 + i:00}-{pages[i]}.png");
        }

        // 6) Tema claro e menu recolhido.
        theme.Apply(AppTheme.Light);
        shell.Open("overview");
        await Task.Delay(1200);
        await CaptureAsync(window, "20-overview-claro.png");
        shell.Open("monitoring");
        await Task.Delay(1000);
        await CaptureAsync(window, "21-monitoring-claro.png");
        theme.Apply(AppTheme.Dark);

        shell.ToggleSidebarCommand.Execute(null);
        shell.ToggleLogPanelCommand.Execute(null);
        shell.Open("devices");
        await Task.Delay(1000);
        await CaptureAsync(window, "22-menu-recolhido-logs.png");
        shell.ToggleSidebarCommand.Execute(null);
        shell.ToggleLogPanelCommand.Execute(null);

        // Janela menor (notebook), para conferir o layout compacto.
        window.Width = 1100;
        window.Height = 720;
        shell.Open("devices");
        await Task.Delay(800);
        await CaptureAsync(window, "23-dispositivos-compacto.png");
        shell.Open("monitoring");
        await Task.Delay(800);
        await CaptureAsync(window, "24-monitoramento-compacto.png");
        window.Width = 1440;
        window.Height = 900;

        // 7) Editores (abertos sem modal só para captura; nada é salvo).
        var devices = await services.GetRequiredService<DeviceService>().ListAsync();
        var device = devices.First(d => d.Name == "ESP32 Reservatório");
        var deviceEditor = services.GetRequiredService<DeviceEditorViewModel>();
        await deviceEditor.InitializeAsync(device);
        await CaptureDialogAsync(new DeviceEditorWindow { DataContext = deviceEditor, Owner = window }, "30-editor-dispositivo.png");

        var variable = (await services.GetRequiredService<VariableService>().ListByDeviceAsync(device.Id))[0];
        var variableEditor = services.GetRequiredService<VariableEditorViewModel>();
        await variableEditor.InitializeAsync(variable, null);
        await CaptureDialogAsync(new VariableEditorWindow { DataContext = variableEditor, Owner = window }, "31-editor-variavel.png");

        var newVariable = services.GetRequiredService<VariableEditorViewModel>();
        await newVariable.InitializeAsync(null, device.Id);
        await CaptureDialogAsync(new VariableEditorWindow { DataContext = newVariable, Owner = window }, "32-nova-variavel.png");

        // 8) Persistência: o cadastro relido do banco deve bater com o criado.
        var reloaded = await services.GetRequiredService<VariableService>().ListAsync();
        Check(reloaded.Count == 11, $"Esperadas 11 variáveis no banco, encontradas {reloaded.Count}.");
        Check(reloaded.All(v => !v.AllowWrite), "Toda variável deve nascer somente leitura.");

        await runtime.StopAsync();
        Log("Aquisição parada.");
    }

    private async Task SeedAsync(IServiceProvider services)
    {
        var deviceService = services.GetRequiredService<DeviceService>();
        var variableService = services.GetRequiredService<VariableService>();

        async Task<Device> AddDevice(string name, string group, string description, int pollingMs, SimulatorDeviceSettings? sim = null)
        {
            var device = new Device
            {
                Name = name,
                Group = group,
                Description = description,
                Manufacturer = "CodeControl",
                Model = "Simulador",
                Location = "Teste de fumaça",
                Protocol = ProtocolType.Simulator,
                PollingIntervalMs = pollingMs,
                ConnectionSettingsJson = sim is null ? null : SimulatorDriver.WriteSettings(sim),
            };
            var result = await deviceService.CreateAsync(device);
            Check(result.IsSuccess, $"Criar dispositivo {name}: {result.ErrorMessage}");
            return result.Value;
        }

        async Task AddVariable(Device device, string name, string? group, DataType type, string? unit, SimulatorSignalSettings signal, int decimals = 2)
        {
            var result = await variableService.CreateAsync(new Variable
            {
                DeviceId = device.Id,
                Name = name,
                Group = group,
                DataType = type,
                Unit = unit,
                Decimals = decimals,
                Simulation = signal,
            });
            Check(result.IsSuccess, $"Criar variável {name}: {result.ErrorMessage}");
        }

        var esp = await AddDevice("ESP32 Reservatório", "Utilidades", "Nível e vazão do reservatório (simulado)", 500);
        await AddVariable(esp, "Nível", "Reservatório", DataType.Float32, "%", new(SimulatorSignalType.Sine, 20, 95, 60), 1);
        await AddVariable(esp, "Vazão de saída", "Reservatório", DataType.Float32, "m³/h", new(SimulatorSignalType.Random, 10, 25, 10));
        await AddVariable(esp, "Pressão de recalque", "Bomba", DataType.Float32, "bar", new(SimulatorSignalType.Ramp, 2, 6, 30));
        await AddVariable(esp, "Bomba ligada", "Bomba", DataType.Boolean, null, new(SimulatorSignalType.Pulse, 0, 1, 8), 0);

        var clp = await AddDevice("CLP Linha 1", "Linha de produção", "Forno e esteira (simulado)", 1000);
        await AddVariable(clp, "Temperatura do forno", "Forno", DataType.Float32, "°C", new(SimulatorSignalType.Sine, 780, 820, 45), 1);
        await AddVariable(clp, "Velocidade da esteira", "Esteira", DataType.Float32, "m/min", new(SimulatorSignalType.Random, 11.5, 12.5, 5));
        await AddVariable(clp, "Peças produzidas", "Produção", DataType.Int32, "pç", new(SimulatorSignalType.Counter, 0, 100000, 1), 0);
        await AddVariable(clp, "Setpoint do forno", "Forno", DataType.Float32, "°C", new(SimulatorSignalType.Constant, 800, 800, 1), 1);

        // Dispositivo com falhas de comunicação simuladas, para exercitar qualidade BAD e reconexão.
        var energia = await AddDevice("Medidor de energia QGBT", "Utilidades", "Falhas simuladas de comunicação (35%)", 1000, new SimulatorDeviceSettings(35, 20));
        await AddVariable(energia, "Potência ativa", "Energia", DataType.Float32, "kW", new(SimulatorSignalType.Random, 120, 180, 10), 1);
        await AddVariable(energia, "Tensão L1", "Energia", DataType.Float32, "V", new(SimulatorSignalType.Sine, 218, 224, 20), 1);
        await AddVariable(energia, "Fator de potência", "Energia", DataType.Float32, null, new(SimulatorSignalType.Random, 0.9, 0.98, 10), 3);

        Log("Cadastro: 3 dispositivos simulados e 11 variáveis.");
    }

    private async Task CaptureLoginAsync(IServiceProvider services, string file)
    {
        var vm = services.GetRequiredService<LoginViewModel>();
        await vm.InitializeAsync();
        var window = new LoginWindow(vm) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        await Task.Delay(600);
        await CaptureAsync(window, file);
        window.Close();
    }

    private async Task CaptureDialogAsync(Window dialog, string file)
    {
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = 0;
        dialog.Top = 0;
        dialog.Show();
        await Task.Delay(700);
        await CaptureAsync(dialog, file);
        dialog.Close();
    }

    /// <summary>Captura a janela inteira no tamanho real (o CI ajusta a resolução da tela para 1920×1080).</summary>
    private async Task CaptureAsync(Window window, string file)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY);
        if (width <= 0 || height <= 0)
        {
            RecordFailure($"{file}: janela sem tamanho para captura.");
            return;
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using (var stream = File.Create(Path.Combine(OutputDirectory, file)))
        {
            encoder.Save(stream);
        }

        Log($"Captura: {file} ({width}×{height})");
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(200);
        }

        return condition();
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            RecordFailure(message);
        }
    }

    private void Log(string line) =>
        _report.Append(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ').AppendLine(line);

    /// <summary>Coleta os avisos de binding do WPF (que normalmente só aparecem na janela de saída do Visual Studio).</summary>
    private sealed class BindingErrorListener : TraceListener
    {
        private readonly StringBuilder _line = new();

        public List<string> Errors { get; } = [];

        public override void Write(string? message) => _line.Append(message);

        public override void WriteLine(string? message)
        {
            _line.Append(message);
            var text = _line.ToString();
            _line.Clear();
            if (text.Contains("BindingExpression", StringComparison.Ordinal) || text.Contains("Cannot find", StringComparison.Ordinal))
            {
                Errors.Add(text);
            }
        }
    }
}
