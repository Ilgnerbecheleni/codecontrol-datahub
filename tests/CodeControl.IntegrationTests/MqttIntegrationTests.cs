using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeControl.Application.Devices;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Protocols.Mqtt;
using MQTTnet;
using MQTTnet.Protocol;
using ProtocolType = CodeControl.Core.Devices.ProtocolType;

namespace CodeControl.IntegrationTests;

/// <summary>
/// Módulo MQTT de ponta a ponta com sockets reais em 127.0.0.1: broker interno (autenticação, permissões),
/// clientes MQTTnet independentes publicando como equipamentos, driver (JSON, retidas, ausentes), conexão
/// externa (o próprio broker visto como broker externo), explorer, escrita e republicação com proteção de loop.
/// </summary>
public sealed class MqttIntegrationTests : IAsyncLifetime
{
    private const string SensorUser = "sensor";
    private const string SensorPassword = "Senha-Sensor-2026";
    private readonly int _port = FreePort();
    private readonly List<IMqttClient> _clients = [];
    private TestEnvironment _env = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    private MqttRuntimeService Mqtt => _env.Get<MqttRuntimeService>();

    private MqttConfigurationService Config => _env.Get<MqttConfigurationService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
        (await Config.SaveBrokerUserAsync(SensorUser, SensorPassword, [new MqttTopicPermission("#", true, true)], true, isNew: true)).IsSuccess.ShouldBeTrue();
        (await Config.SaveBrokerUserAsync("leitor", "Somente-Leitura-1", [new MqttTopicPermission("linha1/#", false, true)], true, isNew: true)).IsSuccess.ShouldBeTrue();
        var saved = await Config.SaveBrokerSettingsAsync(new MqttBrokerSettings { Enabled = true, Port = _port }, SecretUpdate.Keep);
        saved.IsSuccess.ShouldBeTrue(saved.ErrorMessage);
        await Mqtt.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
            }

            client.Dispose();
        }

        await Mqtt.StopAsync(CancellationToken.None);
        await Runtime.StopAsync();
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task Broker_RequiresAuthentication_AndRejectsAnonymousAndWrongPasswords()
    {
        (await Mqtt.GetBrokerStatusAsync()).Running.ShouldBeTrue();

        var anonymous = await TryConnectAsync(null, null);
        anonymous.ShouldNotBe(MqttClientConnectResultCode.Success);

        var wrong = await TryConnectAsync(SensorUser, "senha-errada");
        wrong.ShouldBe(MqttClientConnectResultCode.BadUserNameOrPassword);

        (await TryConnectAsync(SensorUser, SensorPassword)).ShouldBe(MqttClientConnectResultCode.Success);
        await ConnectAsync(SensorUser, SensorPassword);

        var status = await Mqtt.GetBrokerStatusAsync();
        status.RejectedConnections.ShouldBeGreaterThanOrEqualTo(2);
        status.RecentErrors.ShouldContain(e => e.Message.Contains("anônima", StringComparison.Ordinal));
        (await Mqtt.GetBrokerClientsAsync()).ShouldContain(c => c.UserName == SensorUser);
    }

    [Fact]
    public async Task Broker_ListensOnlyOnLoopbackIPv4_ByDefault()
    {
        using var v6 = new MqttClientFactory().CreateMqttClient();
        using var cts = new CancellationTokenSource(3000);
        await Should.ThrowAsync<Exception>(() => v6.ConnectAsync(
            new MqttClientOptionsBuilder().WithTcpServer("::1", _port).WithCredentials(SensorUser, SensorPassword).Build(), cts.Token));
    }

    [Fact]
    public async Task Broker_EnforcesTopicPermissions()
    {
        var reader = await ConnectAsync("leitor", "Somente-Leitura-1");
        var allowed = await reader.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter("linha1/#").Build());
        ((int)allowed.Items.Single().ResultCode).ShouldBeLessThanOrEqualTo(2);
        var denied = await reader.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter("#").Build());
        denied.Items.Single().ResultCode.ShouldBe(MqttClientSubscribeResultCode.NotAuthorized);

        // Publicação sem permissão: o broker descarta (não chega a ninguém).
        await reader.PublishStringAsync("linha1/teste", "1", MqttQualityOfServiceLevel.AtLeastOnce);
        await Task.Delay(200);
        (await Mqtt.GetExplorerTopicsAsync(null, "linha1/teste", 10)).Topics.ShouldBeEmpty();
        (await Mqtt.GetBrokerStatusAsync()).DroppedMessages.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Driver_ReadsSimpleAndJsonPayloads_ParsingEachMessageOnce()
    {
        var device = await CreateDeviceAsync(new MqttDeviceSettings());
        var nivel = await AddVariableAsync(device, "nivel", "casa/reservatorio/nivel", DataType.Float32);
        var temperatura = await AddVariableAsync(device, "temperatura", "industria/forno01/dados", DataType.Float32, "$.temperatura");
        var ligado = await AddVariableAsync(device, "ligado", "industria/forno01/dados", DataType.Boolean, "$.ligado");
        var energia = await AddVariableAsync(device, "energia", "industria/forno01/dados", DataType.Float64, "$.energia.ativa");
        var ausente = await AddVariableAsync(device, "ausente", "industria/forno01/dados", DataType.Float32, "$.nao_existe");
        await Runtime.StartAsync();

        var sensor = await ConnectAsync(SensorUser, SensorPassword);
        await WaitSubscribedAsync(device.Id);
        await sensor.PublishStringAsync("casa/reservatorio/nivel", "75.6", MqttQualityOfServiceLevel.AtLeastOnce);
        await sensor.PublishStringAsync("industria/forno01/dados", """
            { "temperatura": 850.5, "corrente": 3200, "tensao": 380, "ligado": true, "energia": { "ativa": 1250.8 } }
            """, MqttQualityOfServiceLevel.AtLeastOnce);

        var snaps = await Eventually.GetAsync(
            Snapshots,
            s => s[energia.Id].Quality == DataQuality.Good && s[nivel.Id].Quality == DataQuality.Good && s[ausente.Id].Quality == DataQuality.Bad,
            describe: s => $"nivel={s[nivel.Id].Quality}, temperatura={s[temperatura.Id].Quality}, energia={s[energia.Id].Quality}, ausente={s[ausente.Id].Quality}; " +
                           $"dispositivo {Device(device.Id).State}, erro '{Device(device.Id).LastError}', tráfego {Device(device.Id).Traffic}");
        snaps[nivel.Id].Value.Number.ShouldBe(75.6, 0.001);
        snaps[temperatura.Id].Value.Number.ShouldBe(850.5, 0.001);
        snaps[ligado.Id].Value.Boolean.ShouldBeTrue();
        snaps[energia.Id].Value.Number.ShouldBe(1250.8, 0.0001);

        var status = Device(device.Id);
        status.State.ShouldBe(DeviceConnectionState.Connected);
        status.Traffic!.Responses.ShouldBe(2);        // 2 mensagens recebidas...
        status.Traffic.Exceptions.ShouldBe(1);        // ...e um campo ausente
        status.LastError!.ShouldContain("ausente");
    }

    [Fact]
    public async Task Driver_HandlesInvalidPayload_MissingFieldPolicy_AndRetainedMessages()
    {
        var sensor = await ConnectAsync(SensorUser, SensorPassword);
        await sensor.PublishStringAsync("retido/valor", "42", MqttQualityOfServiceLevel.AtLeastOnce, retain: true);

        var device = await CreateDeviceAsync(new MqttDeviceSettings());
        var retido = await AddVariableAsync(device, "retido", "retido/valor", DataType.Int32);
        var json = await AddVariableAsync(device, "json", "maquina/estado", DataType.Float32, "$.v");
        var tolerante = await AddVariableAsync(device, "tolerante", "maquina/estado", DataType.Float32, "$.opcional", ignoreMissing: true);
        await Runtime.StartAsync();

        var first = await Eventually.GetAsync(Snapshots, s => s[retido.Id].Quality == DataQuality.Good);
        first[retido.Id].Value.Number.ShouldBe(42);

        await sensor.PublishStringAsync("maquina/estado", "isto não é json", MqttQualityOfServiceLevel.AtLeastOnce);
        var bad = await Eventually.GetAsync(Snapshots, s => s[json.Id].Quality == DataQuality.Bad);
        bad[tolerante.Id].Quality.ShouldBe(DataQuality.Bad); // payload inválido não é "campo ausente"

        await sensor.PublishStringAsync("maquina/estado", """{"v": 3.5}""", MqttQualityOfServiceLevel.AtLeastOnce);
        var good = await Eventually.GetAsync(Snapshots, s => s[json.Id].Quality == DataQuality.Good);
        good[json.Id].Value.Number.ShouldBe(3.5, 0.001);
        good[tolerante.Id].Quality.ShouldBe(DataQuality.Bad); // continua no estado anterior: o campo ausente foi ignorado
    }

    [Fact]
    public async Task Driver_DiscardsOldAndOutOfOrderMessages_UsingSourceTimestamp()
    {
        var device = await CreateDeviceAsync(new MqttDeviceSettings());
        var variable = await AddVariableAsync(device, "medida", "linha/medida", DataType.Float32, "$.v", timestampPath: "$.ts", maxAgeMs: 60_000);
        await Runtime.StartAsync();
        var sensor = await ConnectAsync(SensorUser, SensorPassword);
        await WaitSubscribedAsync(device.Id);

        var now = DateTimeOffset.UtcNow;
        await sensor.PublishStringAsync("linha/medida", Json(10, now.AddMinutes(-10)));   // velha demais
        await sensor.PublishStringAsync("linha/medida", Json(20, now));                   // aceita
        await sensor.PublishStringAsync("linha/medida", Json(30, now.AddSeconds(-5)));    // fora de ordem
        var snaps = await Eventually.GetAsync(Snapshots, s => s[variable.Id].Quality == DataQuality.Good);
        await Task.Delay(400);
        snaps = Snapshots();
        snaps[variable.Id].Value.Number.ShouldBe(20);
        snaps[variable.Id].Timestamp!.Value.ToUnixTimeMilliseconds().ShouldBe(now.ToUnixTimeMilliseconds());
        Device(device.Id).Traffic!.Timeouts.ShouldBe(2); // descartadas

        static string Json(double v, DateTimeOffset ts) => $$"""{"v": {{v}}, "ts": "{{ts:O}}"}""";
    }

    [Fact]
    public async Task ExternalConnection_SharedByDevices_WithProtectedPassword_AndTestConnection()
    {
        var connection = new MqttConnection { Name = "Broker local", Host = "127.0.0.1", Port = _port, UserName = SensorUser, ProtocolVersion = MqttProtocolVersion.V500 };
        var saved = await Config.SaveConnectionAsync(connection, SecretUpdate.Set(SensorPassword), SecretUpdate.Keep);
        saved.IsSuccess.ShouldBeTrue(saved.ErrorMessage);
        var stored = await Config.GetConnectionAsync(connection.Id);
        stored!.ProtectedPassword.ShouldNotBeNull();
        stored.ProtectedPassword.ShouldNotContain(SensorPassword); // nunca em texto puro

        (await Mqtt.TestConnectionAsync(connection.Id)).Success.ShouldBeTrue();

        var a = await CreateDeviceAsync(new MqttDeviceSettings { ConnectionId = connection.Id }, "Externo A");
        var b = await CreateDeviceAsync(new MqttDeviceSettings { ConnectionId = connection.Id }, "Externo B");
        var va = await AddVariableAsync(a, "a", "ext/a", DataType.Float32);
        var vb = await AddVariableAsync(b, "b", "ext/b", DataType.Float32);
        await Mqtt.ReloadAsync();
        await Runtime.StartAsync();
        await WaitSubscribedAsync(a.Id);
        await WaitSubscribedAsync(b.Id);

        // Retidas: a assinatura no broker externo é assíncrona (SUBSCRIBE/SUBACK); uma mensagem comum publicada
        // antes do SUBACK seria perdida (comportamento normal do MQTT) e deixaria o teste instável.
        var sensor = await ConnectAsync(SensorUser, SensorPassword);
        await sensor.PublishStringAsync("ext/a", "1.5", MqttQualityOfServiceLevel.AtLeastOnce, retain: true);
        await sensor.PublishStringAsync("ext/b", "2.5", MqttQualityOfServiceLevel.AtLeastOnce, retain: true);
        var snaps = await Eventually.GetAsync(Snapshots, s => s[va.Id].Quality == DataQuality.Good && s[vb.Id].Quality == DataQuality.Good);
        snaps[vb.Id].Value.Number.ShouldBe(2.5, 0.001);

        // Uma só conexão para os dois dispositivos (seção 12).
        var statuses = await Mqtt.GetConnectionStatusesAsync();
        var shared = statuses.Single(s => s.ConnectionId == connection.Id);
        shared.Connected.ShouldBeTrue();
        shared.Users.ShouldBe(2);
        (await Mqtt.GetBrokerClientsAsync()).Count(c => c.ClientId.StartsWith("codecontrol-datahub-", StringComparison.Ordinal)).ShouldBe(1);

        // Senha errada: o teste informa o motivo em português.
        (await Config.SaveConnectionAsync(stored, SecretUpdate.Set("errada"), SecretUpdate.Keep)).IsSuccess.ShouldBeTrue();
        var failed = await Mqtt.TestConnectionAsync(connection.Id);
        failed.Success.ShouldBeFalse();
        failed.Message.ShouldContain("recusou");
    }

    [Fact]
    public async Task Write_PublishesToWriteTopic_AndExplorerSeesIt()
    {
        var device = await CreateDeviceAsync(new MqttDeviceSettings { Qos = 1 });
        var setpoint = await AddVariableAsync(device, "setpoint", "forno/setpoint", DataType.Float32, writeTopic: "forno/setpoint/set", allowWrite: true);
        await Runtime.StartAsync();
        await WaitSubscribedAsync(device.Id);

        var received = new ConcurrentQueue<string>();
        var plc = await ConnectAsync(SensorUser, SensorPassword);
        plc.ApplicationMessageReceivedAsync += e =>
        {
            received.Enqueue($"{e.ApplicationMessage.Topic}={e.ApplicationMessage.ConvertPayloadToString()}");
            return Task.CompletedTask;
        };
        await plc.SubscribeAsync("forno/setpoint/set", MqttQualityOfServiceLevel.AtLeastOnce);

        var result = await Runtime.WriteValueAsync(setpoint.Id, VariableValue.FromNumber(905.5), "teste");
        result.Success.ShouldBeTrue(result.Message);
        await Eventually.GetAsync(() => received.ToArray(), r => r.Contains("forno/setpoint/set=905.5"));

        var explorer = await Mqtt.GetExplorerTopicsAsync(null, "setpoint", 50);
        explorer.Active.ShouldBeTrue();
        explorer.Topics.ShouldContain(t => t.Topic == "forno/setpoint/set" && t.Preview == "905.5");
        (await Mqtt.GetExplorerHistoryAsync(null, "forno/setpoint/set")).Single().Payload.ShouldBe("905.5");
    }

    [Fact]
    public async Task Republisher_PublishesSimulatorVariables_AsJsonAndGrouped()
    {
        var device = TestEnvironment.SimulatedDevice("Forno01");
        (await _env.Get<DeviceService>().CreateAsync(device)).IsSuccess.ShouldBeTrue();
        var temp = await CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Temperatura"));
        var press = await CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Pressao"));

        var single = new MqttPublication { Name = "Nuvem", VariableIds = [temp.Id], TopicTemplate = "gw/{device}/{variable}", Trigger = PublicationTrigger.Interval, IntervalMs = 200, Format = PublicationPayloadFormat.Json };
        var grouped = new MqttPublication { Name = "Agrupada", VariableIds = [temp.Id, press.Id], TopicTemplate = "gw/{device}/todas", Trigger = PublicationTrigger.Interval, IntervalMs = 200, Format = PublicationPayloadFormat.GroupedJson };
        (await Config.SavePublicationAsync(single)).IsSuccess.ShouldBeTrue();
        (await Config.SavePublicationAsync(grouped)).IsSuccess.ShouldBeTrue();

        var received = new ConcurrentDictionary<string, string>();
        var cloud = await ConnectAsync(SensorUser, SensorPassword);
        cloud.ApplicationMessageReceivedAsync += e =>
        {
            received[e.ApplicationMessage.Topic] = e.ApplicationMessage.ConvertPayloadToString();
            return Task.CompletedTask;
        };
        await cloud.SubscribeAsync("gw/#");
        await Mqtt.ReloadAsync();
        await Runtime.StartAsync();

        await Eventually.GetAsync(() => received.Count, c => c >= 2, 8000);
        using var one = JsonDocument.Parse(received["gw/Forno01/Temperatura"]);
        one.RootElement.GetProperty("device").GetString().ShouldBe("Forno01");
        one.RootElement.GetProperty("variable").GetString().ShouldBe("Temperatura");
        one.RootElement.GetProperty("quality").GetString().ShouldBe("GOOD");
        one.RootElement.GetProperty("value").GetDouble().ShouldBeInRange(799, 901);
        one.RootElement.GetProperty("unit").GetString().ShouldBe("°C");

        using var all = JsonDocument.Parse(received["gw/Forno01/todas"]);
        all.RootElement.GetProperty("values").GetProperty("Pressao").GetProperty("quality").GetString().ShouldBe("GOOD");

        var statuses = await Mqtt.GetPublicationStatusesAsync();
        statuses.ShouldAllBe(s => s.Published > 0 && s.Failed == 0);
    }

    [Fact]
    public async Task Publication_ThatWouldLoopBack_IsRejected()
    {
        var device = await CreateDeviceAsync(new MqttDeviceSettings());
        var variable = await AddVariableAsync(device, "valor", "eco/+/valor", DataType.Float32);
        var loop = new MqttPublication { Name = "Eco", VariableIds = [variable.Id], TopicTemplate = "eco/{device}/valor" };
        var result = await Config.SavePublicationAsync(loop);
        result.IsFailure.ShouldBeTrue();
        result.ErrorMessage.ShouldContain("Loop");

        // Outro broker de destino não forma loop.
        var external = new MqttConnection { Name = "Nuvem", Host = "127.0.0.1", Port = FreePort() };
        (await Config.SaveConnectionAsync(external, SecretUpdate.Keep, SecretUpdate.Keep)).IsSuccess.ShouldBeTrue();
        loop.ConnectionId = external.Id;
        (await Config.SavePublicationAsync(loop)).IsSuccess.ShouldBeTrue();

        // E a conexão em uso não pode ser excluída.
        var delete = await Config.DeleteConnectionAsync(external.Id);
        delete.IsFailure.ShouldBeTrue();
        delete.ErrorMessage.ShouldContain("Eco");
    }

    [Fact]
    public async Task BrokerSettings_ValidateSafeDefaults()
    {
        var current = await Config.GetBrokerSettingsAsync();
        current.AllowAnonymous.ShouldBeFalse();
        current.ListenAddress.ShouldBe("127.0.0.1");
        current.Users.ShouldAllBe(u => u.PasswordHash.StartsWith("PBKDF2-SHA256$", StringComparison.Ordinal));

        var weak = await Config.SaveBrokerUserAsync("fraco", "123", [new MqttTopicPermission("#", true, true)], true, isNew: true);
        weak.IsFailure.ShouldBeTrue();

        // Não dá para remover todos os usuários com o broker ligado e sem anônimo.
        (await Config.RemoveBrokerUserAsync("leitor")).IsSuccess.ShouldBeTrue();
        var last = await Config.RemoveBrokerUserAsync(SensorUser);
        last.IsFailure.ShouldBeTrue();
        last.ErrorMessage.ShouldContain("autenticação é obrigatória");
    }

    private Dictionary<Guid, VariableSnapshot> Snapshots() => Runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId);

    private DeviceRuntimeStatus Device(Guid id) => Runtime.GetDeviceStatuses().Single(d => d.DeviceId == id);

    /// <summary>
    /// Espera o driver assinar os tópicos (o estado WaitingData chega antes do primeiro ciclo, e uma mensagem
    /// não retida publicada antes da assinatura é perdida, como em qualquer broker MQTT).
    /// </summary>
    private Task<DeviceRuntimeStatus> WaitSubscribedAsync(Guid deviceId) =>
        Eventually.GetAsync(() => Device(deviceId), d => d.State is DeviceConnectionState.WaitingData or DeviceConnectionState.Connected && d.Traffic?.Requests > 0);

    private async Task<MqttClientConnectResultCode> TryConnectAsync(string? user, string? password)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", _port).WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500);
        if (user is not null)
        {
            builder = builder.WithCredentials(user, password);
        }

        try
        {
            var result = await client.ConnectAsync(builder.Build());
            return result.ResultCode;
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException)
        {
            return MqttClientConnectResultCode.UnspecifiedError;
        }
    }

    private async Task<IMqttClient> ConnectAsync(string user, string password)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        _clients.Add(client);
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", _port)
            .WithClientId($"teste-{Guid.NewGuid():N}")
            .WithCredentials(user, password)
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .Build());
        return client;
    }

    private async Task<Device> CreateDeviceAsync(MqttDeviceSettings settings, string name = "Sensores MQTT")
    {
        var device = new Device
        {
            Name = name,
            Protocol = ProtocolType.Mqtt,
            PollingIntervalMs = 100,
            TimeoutMs = 2000,
            ReconnectIntervalMs = 500,
            ConnectionSettingsJson = settings.Write(),
        };
        var result = await _env.Get<DeviceService>().CreateAsync(device);
        result.IsSuccess.ShouldBeTrue(result.ErrorMessage);
        return result.Value;
    }

    private async Task<Variable> AddVariableAsync(
        Device device, string name, string topic, DataType type, string? jsonPath = null, bool ignoreMissing = false,
        string? timestampPath = null, int? maxAgeMs = null, string? writeTopic = null, bool allowWrite = false)
    {
        var variable = new Variable
        {
            DeviceId = device.Id,
            Name = name,
            Address = topic,
            DataType = type,
            Decimals = 3,
            AllowWrite = allowWrite,
            StaleTimeoutMs = 60_000,
            ProtocolSettingsJson = new MqttVariableSettings
            {
                JsonPath = jsonPath,
                IgnoreMissingField = ignoreMissing,
                TimestampPath = timestampPath,
                MaxMessageAgeMs = maxAgeMs,
                WriteTopic = writeTopic,
            }.Write(),
        };
        return await CreateAsync(variable);
    }

    private async Task<Variable> CreateAsync(Variable variable)
    {
        var result = await _env.Get<VariableService>().CreateAsync(variable);
        result.IsSuccess.ShouldBeTrue(result.ErrorMessage);
        return result.Value;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
