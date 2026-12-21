using System.Windows;
using CodeControl.Application.Devices;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Mqtt;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 4 no teste de fumaça: broker interno com autenticação, conexão externa (apontando para o próprio
/// broker, para não depender de serviço de terceiros), variáveis JSON, publicação manual, republicação e explorer.
/// Tudo pelos mesmos serviços e pelo mesmo <see cref="IMqttRuntime"/> que a interface usa (no CI de serviço, via pipe).
/// </summary>
internal sealed partial class SmokeTest
{
    private const int MqttPort = 18830;
    private const int MqttVariableCount = 4;
    private const string MqttUser = "sensor-linha1";
    private const string MqttPassword = "SensorMqtt2026";
    private const string SensorTopic = "fabrica/linha1/sensor1";
    private const string StatusTopic = "fabrica/linha1/status";

    private static readonly string[] MqttVariableNames = ["Temperatura (MQTT)", "Energia ativa (MQTT)", "Status da linha (MQTT)", "Umidade (MQTT externo)"];

    private Device? _mqttDevice;
    private Device? _mqttExternalDevice;
    private Guid? _mqttConnectionId;
    private Guid? _mqttPublicationId;

    private async Task SetupMqttAsync(IServiceProvider services)
    {
        var config = services.GetRequiredService<MqttConfigurationService>();
        var mqtt = services.GetRequiredService<IMqttRuntime>();

        // Padrão seguro: desligado e restrito ao próprio computador.
        var defaults = await config.GetBrokerSettingsAsync();
        Check(!defaults.Enabled && !defaults.AllowAnonymous && defaults.ListenAddress == MqttBrokerSettings.Loopback,
            "O broker deve vir desligado, sem anônimo e restrito a 127.0.0.1.");

        var user = await config.SaveBrokerUserAsync(MqttUser, MqttPassword, [new MqttTopicPermission("#", true, true)], enabled: true, isNew: true);
        Check(user.IsSuccess, "Criar usuário do broker: " + user.ErrorMessage);
        var weak = await config.SaveBrokerUserAsync("fraco", "123", [new MqttTopicPermission("#", true, true)], enabled: true, isNew: true);
        Check(weak.IsFailure, "Senha curta para usuário do broker deveria ser recusada.");
        var saved = await config.SaveBrokerSettingsAsync(defaults with { Enabled = true, Port = MqttPort }, SecretUpdate.Keep);
        Check(saved.IsSuccess, "Habilitar broker: " + saved.ErrorMessage);

        var running = await WaitAsync(async () => (await mqtt.GetBrokerStatusAsync()).Running, TimeSpan.FromSeconds(20));
        var status = await mqtt.GetBrokerStatusAsync();
        Check(running, $"O broker interno deveria iniciar na porta {MqttPort}: {string.Join("; ", status.RecentErrors.Select(e => e.Message))}");
        Log($"Broker MQTT: {(status.Running ? "em execução" : "parado")} em {status.ListenAddress}:{status.Port}, {status.UserCount} usuário(s), anônimo {(status.AllowAnonymous ? "sim" : "não")}.");

        // Conexão "externa" para o próprio broker: exercita o cliente MQTT real (TCP, autenticação, senha protegida).
        var connection = new MqttConnection { Name = "Broker local (teste)", Host = "127.0.0.1", Port = MqttPort, UserName = MqttUser };
        var conn = await config.SaveConnectionAsync(connection, SecretUpdate.Set(MqttPassword), SecretUpdate.Keep);
        Check(conn.IsSuccess, "Criar conexão MQTT: " + conn.ErrorMessage);
        _mqttConnectionId = conn.IsSuccess ? conn.Value.Id : null;
        var stored = conn.IsSuccess ? await config.GetConnectionAsync(conn.Value.Id) : null;
        Check(stored?.ProtectedPassword is { } p && !p.Contains(MqttPassword, StringComparison.Ordinal), "A senha da conexão deve ficar protegida, nunca em texto puro.");
        if (_mqttConnectionId is { } id)
        {
            var test = await mqtt.TestConnectionAsync(id);
            Check(test.Success, "Testar conexão MQTT: " + test.Message);
            Log("Conexão MQTT externa: teste — " + test.Message);
        }

        // Dispositivos e variáveis MQTT.
        var deviceService = services.GetRequiredService<DeviceService>();
        var variableService = services.GetRequiredService<VariableService>();
        _mqttDevice = await AddMqttDevice(deviceService, "Sensores da linha 1 (MQTT)", null);
        _mqttExternalDevice = _mqttConnectionId is null ? null : await AddMqttDevice(deviceService, "Gateway pela conexão externa (MQTT)", _mqttConnectionId);

        async Task AddMqttVariable(Device? device, string name, string topic, string? path, DataType type, string? unit)
        {
            if (device is null)
            {
                return;
            }

            var result = await variableService.CreateAsync(new Variable
            {
                DeviceId = device.Id, Name = name, Group = "MQTT", Address = topic, DataType = type, Unit = unit, Decimals = type.IsNumeric() ? 2 : 0,
                ProtocolSettingsJson = new MqttVariableSettings { JsonPath = path, TimestampPath = path is null ? null : "$.ts" }.Write(),
            });
            Check(result.IsSuccess, $"Criar variável MQTT {name}: {result.ErrorMessage}");
        }

        await AddMqttVariable(_mqttDevice, "Temperatura (MQTT)", SensorTopic, "$.temperatura", DataType.Float64, "°C");
        await AddMqttVariable(_mqttDevice, "Energia ativa (MQTT)", SensorTopic, "$.energia.ativa", DataType.Float64, "kWh");
        await AddMqttVariable(_mqttDevice, "Status da linha (MQTT)", StatusTopic, null, DataType.String, null);
        await AddMqttVariable(_mqttExternalDevice, "Umidade (MQTT externo)", SensorTopic, "$.umidade", DataType.Float64, "%");

        // Republicação de variáveis simuladas no broker interno (gateway).
        var simulated = (await variableService.ListAsync()).Where(v => v.Name is "Nível" or "Potência ativa").Select(v => v.Id).ToList();
        if (simulated.Count == 0)
        {
            simulated = [.. (await variableService.ListAsync()).Take(2).Select(v => v.Id)];
        }

        var publication = await config.SavePublicationAsync(new MqttPublication
        {
            Name = "Simulador para o broker interno",
            VariableIds = simulated,
            TopicTemplate = "datahub/{device}/{variable}",
            Trigger = PublicationTrigger.Interval,
            IntervalMs = 1000,
            Format = PublicationPayloadFormat.Json,
        });
        Check(publication.IsSuccess, "Criar republicação: " + publication.ErrorMessage);
        _mqttPublicationId = publication.IsSuccess ? publication.Value.Id : null;

        // Loop: republicar uma variável MQTT no próprio tópico que ela assina deve ser recusado.
        var loop = await config.SavePublicationAsync(new MqttPublication
        {
            Name = "Loop proibido",
            VariableIds = [.. (await variableService.ListByDeviceAsync(_mqttDevice!.Id)).Take(1).Select(v => v.Id)],
            TopicTemplate = SensorTopic,
        });
        Check(loop.IsFailure, "Republicação em loop deveria ser recusada.");
        Log($"Cadastro MQTT: 2 dispositivos, {MqttVariableCount} variáveis, 1 conexão externa e 1 republicação ({simulated.Count} variáveis).");
    }

    private async Task<Device> AddMqttDevice(DeviceService deviceService, string name, Guid? connectionId)
    {
        var created = await deviceService.CreateAsync(new Device
        {
            Name = name,
            Group = "MQTT",
            Description = connectionId is null ? "Sensores publicando no broker interno do DataHub" : "Mesmos tópicos, lidos por uma conexão de broker externo",
            Protocol = ProtocolType.Mqtt,
            PollingIntervalMs = 10_000,
            ConnectionSettingsJson = new MqttDeviceSettings { ConnectionId = connectionId, Qos = 1 }.Write(),
        });
        Check(created.IsSuccess, $"Criar dispositivo MQTT {name}: {created.ErrorMessage}");
        return created.Value;
    }

    /// <summary>Publica como um sensor faria (publicação manual auditada) e confere os valores lidos pelo driver.</summary>
    private async Task CheckMqttAsync(IServiceProvider services, IRuntimeClient runtime)
    {
        if (_mqttDevice is null)
        {
            return;
        }

        var operations = services.GetRequiredService<MqttOperationsService>();
        var mqtt = services.GetRequiredService<IMqttRuntime>();
        var ids = (await services.GetRequiredService<VariableService>().ListAsync()).ToDictionary(v => v.Name, v => v.Id);
        var mqttIds = MqttVariableNames
            .Where(ids.ContainsKey).Select(n => ids[n]).ToHashSet();

        var good = await WaitAsync(async () =>
        {
            var ts = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            var payload = $"{{\"temperatura\": 23.5, \"umidade\": 61.2, \"energia\": {{\"ativa\": 1520.4, \"reativa\": 210.0}}, \"ts\": \"{ts}\"}}";
            var sent = await operations.PublishAsync(new MqttPublishRequest(null, SensorTopic, payload, 1, Retain: true));
            Check(sent.IsSuccess, "Publicar MQTT: " + sent.ErrorMessage);
            await operations.PublishAsync(new MqttPublishRequest(null, StatusTopic, "OPERANDO", 1, Retain: true));
            return runtime.GetVariableSnapshots().Count(s => mqttIds.Contains(s.VariableId) && s.Quality == DataQuality.Good) == mqttIds.Count;
        }, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(1));
        var snapshots = runtime.GetVariableSnapshots().Where(s => mqttIds.Contains(s.VariableId)).ToDictionary(s => s.VariableId);
        Check(good, $"As variáveis MQTT deveriam chegar a GOOD: {string.Join("; ", snapshots.Values.Select(s => $"{s.Quality} ({s.ErrorCount} erros)"))}");
        Check(snapshots.GetValueOrDefault(ids["Temperatura (MQTT)"])?.Value.Number == 23.5, "Temperatura MQTT ($.temperatura) deveria ser 23,5.");
        Check(snapshots.GetValueOrDefault(ids["Energia ativa (MQTT)"])?.Value.Number == 1520.4, "Energia MQTT ($.energia.ativa) deveria ser 1520,4.");
        Check(snapshots.GetValueOrDefault(ids["Status da linha (MQTT)"])?.Value.Text == "OPERANDO", "Status MQTT (payload simples) deveria ser OPERANDO.");
        if (ids.TryGetValue("Umidade (MQTT externo)", out var humidity))
        {
            Check(snapshots.GetValueOrDefault(humidity)?.Value.Number == 61.2, "Umidade pela conexão externa deveria ser 61,2.");
        }

        // Republicação e explorer: os tópicos datahub/... devem aparecer no broker interno.
        var republished = await WaitAsync(async () =>
            (await mqtt.GetExplorerTopicsAsync(null, "datahub/", 50)).Topics.Count > 0 &&
            (await mqtt.GetPublicationStatusesAsync()).Any(p => p.PublicationId == _mqttPublicationId && p.Published > 0), TimeSpan.FromSeconds(15));
        var explorer = await mqtt.GetExplorerTopicsAsync(null, null, 100);
        var publicationStatus = (await mqtt.GetPublicationStatusesAsync()).FirstOrDefault(p => p.PublicationId == _mqttPublicationId);
        Check(republished, $"A republicação deveria publicar em datahub/... (publicadas: {publicationStatus?.Published}, erro: {publicationStatus?.LastError ?? "nenhum"}).");
        Check(explorer.Topics.Any(t => t.Topic == SensorTopic), "O explorer do broker interno deveria listar " + SensorTopic);

        var broker = await mqtt.GetBrokerStatusAsync();
        var clients = await mqtt.GetBrokerClientsAsync();
        var connections = await mqtt.GetConnectionStatusesAsync();
        Check(clients.Any(c => c.UserName == MqttUser), "A conexão externa deveria aparecer como cliente autenticado do broker interno.");
        Check(connections.Any(c => c.ConnectionId == _mqttConnectionId && c.Connected), "A conexão externa deveria estar conectada.");
        Log($"MQTT: {broker.TopicCount} tópicos, {broker.MessagesIn} mensagens recebidas, {clients.Count} cliente(s) TCP; republicação: {publicationStatus?.Published} mensagens; explorer: {explorer.TotalTopics} tópicos.");
    }

    private async Task CaptureMqttAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        if (_mqttDevice is null)
        {
            return;
        }

        // Explorer com um tópico selecionado (árvore expandida até ele).
        shell.Open("mqtt-explorer");
        await Task.Delay(2500);
        if (shell.SelectedDocument is MqttExplorerViewModel explorer)
        {
            explorer.ExpandAllCommand.Execute(null);
            await Task.Delay(400);
            var node = Find(explorer.Roots, SensorTopic);
            Check(node is not null, "O explorer da interface deveria mostrar o tópico " + SensorTopic);
            if (node is not null)
            {
                node.IsSelected = true;
                explorer.SelectedNode = node;
                await Task.Delay(1500);
                Check(explorer.PayloadKind == "JSON", $"O payload de {SensorTopic} deveria ser exibido como JSON formatado (foi: {explorer.PayloadKind}).");
            }

            await CaptureAsync(window, "19-mqtt-explorer-mensagem.png");

            if (explorer.SelectedMessage is { } message && explorer.SelectedSource is { } source)
            {
                var import = services.GetRequiredService<MqttImportViewModel>();
                await import.InitializeAsync(source, SensorTopic, message.Message.Payload);
                Check(import.Fields.Any(f => f.Path == "$.energia.ativa" && f.PreviewOk), "A descoberta de campos deveria encontrar $.energia.ativa.");
                await CaptureDialogAsync(new EditorDialogWindow { DataContext = import, Owner = window, Width = 980, Height = 760 }, "40-mqtt-criar-variaveis.png");
            }
        }

        var config = services.GetRequiredService<MqttConfigurationService>();
        if (_mqttConnectionId is { } connectionId && await config.GetConnectionAsync(connectionId) is { } connection)
        {
            var editor = services.GetRequiredService<MqttConnectionEditorViewModel>();
            await editor.InitializeAsync(connection);
            await CaptureDialogAsync(new EditorDialogWindow { DataContext = editor, Owner = window, Width = 760, Height = 720 }, "41-mqtt-conexao.png");
        }

        if ((await config.ListPublicationsAsync()) is [var publication, ..])
        {
            var editor = services.GetRequiredService<MqttPublicationEditorViewModel>();
            await editor.InitializeAsync(publication);
            await CaptureDialogAsync(new EditorDialogWindow { DataContext = editor, Owner = window, Width = 900, Height = 780 }, "42-mqtt-republicacao.png");
        }

        if ((await config.GetBrokerSettingsAsync()).FindUser(MqttUser) is { } user)
        {
            var editor = services.GetRequiredService<MqttBrokerUserEditorViewModel>();
            await editor.InitializeAsync(user);
            await CaptureDialogAsync(new EditorDialogWindow { DataContext = editor, Owner = window, Width = 640, Height = 600 }, "43-mqtt-usuario-broker.png");
        }

        var deviceEditor = services.GetRequiredService<DeviceEditorViewModel>();
        await deviceEditor.InitializeAsync(_mqttDevice);
        await CaptureDialogAsync(new DeviceEditorWindow { DataContext = deviceEditor, Owner = window }, "44-editor-dispositivo-mqtt.png", "MqttSection");

        var variables = await services.GetRequiredService<VariableService>().ListByDeviceAsync(_mqttDevice.Id);
        if (variables.FirstOrDefault(v => v.Name == "Energia ativa (MQTT)") is { } energy)
        {
            var variableEditor = services.GetRequiredService<VariableEditorViewModel>();
            await variableEditor.InitializeAsync(energy, null);
            Check(variableEditor.MqttPreview.StartsWith("Valor lido: 1520.4", StringComparison.Ordinal), "Prévia MQTT do editor de variável: " + variableEditor.MqttPreview);
            await CaptureDialogAsync(new VariableEditorWindow { DataContext = variableEditor, Owner = window }, "45-editor-variavel-mqtt.png", "MqttSection");
        }
    }

    private static TopicNode? Find(IEnumerable<TopicNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (node.Path == path)
            {
                return node;
            }

            if (path.StartsWith(node.Path + "/", StringComparison.Ordinal) && Find(node.Children, path) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static async Task<bool> WaitAsync(Func<Task<bool>> condition, TimeSpan timeout, TimeSpan? interval = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(interval ?? TimeSpan.FromMilliseconds(300));
        }

        return await condition();
    }
}
