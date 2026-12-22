using CodeControl.Application.Devices;
using CodeControl.Application.Values;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Rockwell;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 10: CLP Rockwell por EtherNet/IP contra o <c>ab_server</c> da libplctag (simulador ControlLogix
/// compilado no CI). Valida que a biblioteca nativa carrega no pacote real, inclusive no serviço instalado.
/// </summary>
internal sealed partial class SmokeTest
{
    private const int RockwellVariableCount = 5;

    private Device? _rockwellDevice;

    /// <summary>ab_server de teste (CI) no formato host:porta, com as tags Velocidade, Contagem, Ligado, Receita e Setpoint.</summary>
    public (string Host, int Port)? RockwellTestServer { get; private set; }

    private int RockwellExtraVariables => _rockwellDevice is null ? 0 : RockwellVariableCount;

    private int RockwellExtraWritable => _rockwellDevice is null ? 0 : 1;

    private void ParseRockwellArgument(string[] args)
    {
        var index = Array.IndexOf(args, "--rockwell-test");
        if (index >= 0 && index + 1 < args.Length)
        {
            var parts = args[index + 1].Split(':');
            RockwellTestServer = (parts[0], parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : RockwellDeviceSettings.DefaultPort);
        }
    }

    private async Task SeedRockwellAsync(DeviceService deviceService, VariableService variableService)
    {
        if (RockwellTestServer is not { } server)
        {
            return;
        }

        var created = await deviceService.CreateAsync(new Device
        {
            Name = "CompactLogix de teste (EtherNet/IP)",
            Group = "Linha de produção",
            Description = "Simulador ab_server da libplctag",
            Manufacturer = "Rockwell Automation",
            Model = "CompactLogix (simulado)",
            Location = "Teste de fumaça",
            Protocol = ProtocolType.EtherNetIp,
            PollingIntervalMs = 500,
            TimeoutMs = 3000,
            ConnectionSettingsJson = new RockwellDeviceSettings { Host = server.Host, Port = server.Port, Family = RockwellPlcFamily.CompactLogix, Path = "1,0" }.Write(),
        });
        Check(created.IsSuccess, "Criar dispositivo EtherNet/IP: " + created.ErrorMessage);
        if (created.IsFailure)
        {
            return;
        }

        var device = created.Value;
        async Task Add(string name, string address, DataType type, string? unit, int decimals = 2, bool write = false)
        {
            var result = await variableService.CreateAsync(new Variable { DeviceId = device.Id, Name = name, Group = "Rockwell", Address = address, DataType = type, Unit = unit, Decimals = decimals, AllowWrite = write });
            Check(result.IsSuccess, $"Criar variável EtherNet/IP {name}: {result.ErrorMessage}");
        }

        await Add("Velocidade da esteira (Rockwell)", "Velocidade", DataType.Float32, "m/min");
        await Add("Peças produzidas (Rockwell)", "Contagem[3]", DataType.Int32, "pç", 0);
        await Add("Motor ligado (Rockwell)", "Ligado", DataType.Boolean, null, 0);
        await Add("Receita ativa (Rockwell)", "Receita", DataType.String, null, 0);
        await Add("Setpoint de velocidade (Rockwell)", "Setpoint", DataType.Float32, "m/min", 1, write: true);
        _rockwellDevice = device;
        Log($"Cadastro: CLP EtherNet/IP em {server.Host}:{server.Port} com {RockwellVariableCount} variáveis.");
    }

    private async Task CheckRockwellAsync(IServiceProvider services, IRuntimeClient runtime)
    {
        if (_rockwellDevice is not { } device)
        {
            return;
        }

        var ids = (await services.GetRequiredService<VariableService>().ListByDeviceAsync(device.Id)).ToDictionary(v => v.Name, v => v.Id);
        var good = await WaitAsync(
            () => runtime.GetVariableSnapshots().Count(s => s.DeviceId == device.Id && s.Quality == DataQuality.Good) == RockwellVariableCount,
            TimeSpan.FromSeconds(30));
        var status = runtime.GetDeviceStatuses().FirstOrDefault(s => s.DeviceId == device.Id);
        Check(good, $"As variáveis EtherNet/IP deveriam chegar a GOOD. Estado: {status?.State}; último erro: {status?.LastError ?? "nenhum"}.");

        var setpoint = ids["Setpoint de velocidade (Rockwell)"];
        var write = await services.GetRequiredService<ValueWriteService>().WriteAsync(setpoint, VariableValue.FromNumber(42.5), "0");
        Check(write.IsSuccess && write.Value.Success, "Escrita EtherNet/IP: " + (write.IsSuccess ? write.Value.Message : write.ErrorMessage));
        var readBack = await WaitAsync(
            () => runtime.GetVariableSnapshots().FirstOrDefault(s => s.VariableId == setpoint)?.Value.Number is { } v && Math.Abs(v - 42.5) < 1e-6,
            TimeSpan.FromSeconds(10));
        Check(readBack, "O setpoint gravado no CLP (42,5) deveria ser lido de volta.");
        status = runtime.GetDeviceStatuses().FirstOrDefault(s => s.DeviceId == device.Id);
        Log($"EtherNet/IP: {status?.Endpoint} · {status?.Traffic?.Requests} pedidos, {status?.Traffic?.Timeouts} timeouts · escrita e leitura de volta {(readBack ? "OK" : "FALHOU")}.");
    }

    private async Task CaptureRockwellAsync(IServiceProvider services, System.Windows.Window window)
    {
        if (_rockwellDevice is not { } device)
        {
            return;
        }

        var editor = services.GetRequiredService<DeviceEditorViewModel>();
        await editor.InitializeAsync(device);
        Check(editor.IsRockwell && editor.RockwellNeedsPath, "O editor deveria mostrar a seção EtherNet/IP com o caminho da CPU.");
        await CaptureDialogAsync(new DeviceEditorWindow { DataContext = editor, Owner = window }, "37-editor-rockwell.png", "RockwellSection");

        var variable = (await services.GetRequiredService<VariableService>().ListByDeviceAsync(device.Id)).Single(v => v.Address == "Contagem[3]");
        var variableEditor = services.GetRequiredService<VariableEditorViewModel>();
        await variableEditor.InitializeAsync(variable, null);
        Check(variableEditor.AddressIsValid && variableEditor.AddressInfo?.Contains("DINT", StringComparison.Ordinal) == true, "O editor deveria reconhecer Contagem[3] como DINT: " + variableEditor.AddressInfo);
        await CaptureDialogAsync(new VariableEditorWindow { DataContext = variableEditor, Owner = window }, "38-variavel-rockwell.png");
    }
}
