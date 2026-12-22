using System.Security.Cryptography;
using System.Text.Json;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Infrastructure.Security;
using CodeControl.Protocols.Mqtt;
using MQTTnet;

namespace CodeControl.UnitTests;

public sealed class MqttTopicTests
{
    [Theory]
    [InlineData("a/b/c", "a/b/c", true)]
    [InlineData("a/+/c", "a/b/c", true)]
    [InlineData("a/+/c", "a/b/d", false)]
    [InlineData("a/#", "a", true)]
    [InlineData("a/#", "a/b/c/d", true)]
    [InlineData("#", "qualquer/coisa", true)]
    [InlineData("+", "a", true)]
    [InlineData("+", "a/b", false)]
    [InlineData("a/b", "a", false)]
    [InlineData("a", "a/b", false)]
    [InlineData("+/+", "/x", true)]
    [InlineData("+/", "/", true)]
    [InlineData("sport/+", "sport/", true)]
    [InlineData("sport/+", "sport", false)]
    [InlineData("#", "$SYS/broker", false)]
    [InlineData("+/broker", "$SYS/broker", false)]
    [InlineData("$SYS/#", "$SYS/broker", true)]
    [InlineData("casa/reservatorio/nivel", "casa/reservatorio/nivel", true)]
    public void Matches_FollowsTheSpecification(string filter, string topic, bool expected) =>
        MqttTopic.Matches(filter, topic).ShouldBe(expected);

    [Fact]
    public void Matches_AgreesWithMqttnet_OnManyCombinations()
    {
        // "+/" fica de fora: pela especificação (4.7.1.3) '+' casa com nível vazio, então "+/" casa com "/";
        // o MQTTnet 5.2 responde que não. Esse caso está coberto pelo teste anterior, seguindo a especificação.
        string[] filters = ["#", "+", "a/#", "a/+", "a/+/c", "+/b/#", "a/b/c", "+/+/+", "a/b/#", "/#"];
        string[] topics = ["a", "a/b", "a/b/c", "a/b/c/d", "x/b/c", "/a", "a/", "/", "b/b", "a/x/c"];
        foreach (var filter in filters)
        {
            foreach (var topic in topics)
            {
                var expected = MqttTopicFilterComparer.Compare(topic, filter) == MqttTopicFilterCompareResult.IsMatch;
                MqttTopic.Matches(filter, topic).ShouldBe(expected, $"filtro {filter}, tópico {topic}");
            }
        }
    }

    [Theory]
    [InlineData("a/b", null)]
    [InlineData("a/+/c", null)]
    [InlineData("a/#", null)]
    [InlineData("a/#/c", "#")]
    [InlineData("a/b#", "#")]
    [InlineData("a/b+/c", "+")]
    [InlineData("", "Informe")]
    public void ValidateFilter_ExplainsWildcardRules(string filter, string? expectedFragment)
    {
        var error = MqttTopic.ValidateFilter(filter);
        if (expectedFragment is null)
        {
            error.ShouldBeNull();
        }
        else
        {
            error.ShouldNotBeNull().ShouldContain(expectedFragment);
        }
    }

    [Fact]
    public void ValidateTopicName_RejectsWildcards() => MqttTopic.ValidateTopicName("a/+/b").ShouldNotBeNull().ShouldContain("curingas");

    [Theory]
    [InlineData("linha1/temp", "linha1/#", true)]
    [InlineData("linha1/#", "linha1/#", true)]
    [InlineData("linha1/+/temp", "linha1/#", true)]
    [InlineData("#", "linha1/#", false)]
    [InlineData("linha2/temp", "linha1/#", false)]
    [InlineData("+/temp", "linha1/+", false)]
    [InlineData("a/b", "+/b", true)]
    [InlineData("a/+", "a/b", false)]
    [InlineData("a/b/c", "a/+", false)]
    [InlineData("qualquer", "#", true)]
    public void IsCoveredBy_PreventsSubscribingBeyondPermission(string filter, string allowed, bool expected) =>
        MqttTopic.IsCoveredBy(filter, allowed).ShouldBe(expected);

    [Fact]
    public void SanitizeLevel_RemovesSeparatorsAndWildcards() => MqttTopic.SanitizeLevel(" Forno #1/A+ ").ShouldBe("Forno _1_A_");
}

public sealed class JsonPathTests
{
    private const string Sample = """
        { "temperatura": 850.5, "corrente": 3200, "ligado": true, "energia": { "ativa": 1250.8 },
          "sensores": [ { "valor": 1 }, { "valor": 2 } ], "com espaço": "x", "nulo": null }
        """;

    [Theory]
    [InlineData("$.temperatura", "850.5")]
    [InlineData("temperatura", "850.5")]
    [InlineData("$.energia.ativa", "1250.8")]
    [InlineData("$.sensores[1].valor", "2")]
    [InlineData("$['com espaço']", "\"x\"")]
    [InlineData("$", null)]
    public void Evaluates_SupportedSyntax(string path, string? expectedRaw)
    {
        using var doc = JsonDocument.Parse(Sample);
        JsonPath.Parse(path).TryEvaluate(doc.RootElement, out var value).ShouldBeTrue();
        if (expectedRaw is not null)
        {
            value.GetRawText().ShouldBe(expectedRaw);
        }
    }

    [Theory]
    [InlineData("$.nao.existe")]
    [InlineData("$.sensores[5].valor")]
    [InlineData("$.temperatura.x")]
    public void MissingFields_ReturnFalse(string path)
    {
        using var doc = JsonDocument.Parse(Sample);
        JsonPath.Parse(path).TryEvaluate(doc.RootElement, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("$..x")]
    [InlineData("$.a[")]
    [InlineData("$.a[x]")]
    [InlineData("$['a")]
    public void InvalidSyntax_IsRejectedWithMessage(string path)
    {
        JsonPath.TryParse(path, out _, out var error).ShouldBeFalse();
        error.ShouldContain("Caminho JSON inválido");
    }

    [Fact]
    public void DiscoverFields_ListsLeavesWithPathsAndSuggestedNames()
    {
        using var doc = JsonDocument.Parse(Sample);
        var fields = JsonPath.DiscoverFields(doc.RootElement);
        fields.Select(f => f.Path).ShouldBe(["$.temperatura", "$.corrente", "$.ligado", "$.energia.ativa", "$.sensores[0].valor", "$.sensores[1].valor", "$['com espaço']", "$.nulo"]);
        fields.Single(f => f.Path == "$.energia.ativa").SuggestedName.ShouldBe("energia_ativa");
        fields.Single(f => f.Path == "$.sensores[1].valor").SuggestedName.ShouldBe("sensores_1_valor");
        fields.Single(f => f.Path == "$.ligado").Kind.ShouldBe(JsonValueKind.True);

        // Os caminhos descobertos voltam a ser interpretados pelo mesmo parser.
        foreach (var field in fields)
        {
            JsonPath.Parse(field.Path).TryEvaluate(doc.RootElement, out _).ShouldBeTrue(field.Path);
        }
    }
}

public sealed class MqttPayloadDecoderTests
{
    [Theory]
    [InlineData("75.6", DataType.Float32, 75.6)]
    [InlineData("75,6", DataType.Float32, 75.6)]
    [InlineData(" 12 ", DataType.Int16, 12)]
    [InlineData("\"42\"", DataType.Int32, 42)]
    [InlineData("true", DataType.UInt16, 1)]
    public void SimpleMessages_BecomeNumbers(string payload, DataType type, double expected)
    {
        using var p = MqttPayload.Parse(payload);
        var result = MqttPayloadDecoder.Extract(p, new MqttVariableSettings(), type);
        result.Success.ShouldBeTrue(result.Error);
        result.Value.Number.ShouldBe(expected, 0.0001);
    }

    [Theory]
    [InlineData("ON", true)]
    [InlineData("desligado", false)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    public void Booleans_AcceptCommonWords(string payload, bool expected)
    {
        using var p = MqttPayload.Parse(payload);
        MqttPayloadDecoder.Extract(p, new MqttVariableSettings(), DataType.Boolean).Value.Boolean.ShouldBe(expected);
    }

    [Fact]
    public void JsonFields_MissingAndInvalid_AreReportedSeparately()
    {
        using var json = MqttPayload.Parse("""{"a": 1, "b": null, "obj": {"x": 1}}""");
        MqttPayloadDecoder.Extract(json, new MqttVariableSettings { JsonPath = "$.a" }, DataType.Float32).Value.Number.ShouldBe(1);
        var missing = MqttPayloadDecoder.Extract(json, new MqttVariableSettings { JsonPath = "$.c" }, DataType.Float32);
        missing.Missing.ShouldBeTrue();
        missing.Error.ShouldNotBeNull().ShouldContain("ausente");
        MqttPayloadDecoder.Extract(json, new MqttVariableSettings { JsonPath = "$.b" }, DataType.Float32).Missing.ShouldBeTrue();
        MqttPayloadDecoder.Extract(json, new MqttVariableSettings { JsonPath = "$.obj" }, DataType.Float32).Error.ShouldNotBeNull().ShouldContain("objeto");
        MqttPayloadDecoder.Extract(json, new MqttVariableSettings { JsonPath = "$.obj" }, DataType.String).Value.Text.ShouldBe("""{"x": 1}""");

        using var text = MqttPayload.Parse("não é json");
        var invalid = MqttPayloadDecoder.Extract(text, new MqttVariableSettings { JsonPath = "$.a" }, DataType.Float32);
        invalid.Missing.ShouldBeFalse();
        invalid.Error.ShouldNotBeNull().ShouldContain("JSON");

        using var broken = MqttPayload.Parse("{\"a\": ");
        broken.IsJson.ShouldBeFalse();
        broken.JsonError.ShouldNotBeNull().ShouldContain("JSON inválido");
    }

    [Fact]
    public void SourceTimestamp_AcceptsIsoAndUnixEpoch()
    {
        using var iso = MqttPayload.Parse("""{"v": 1, "ts": "2026-12-21T13:00:00Z"}""");
        var a = MqttPayloadDecoder.Extract(iso, new MqttVariableSettings { JsonPath = "$.v", TimestampPath = "$.ts" }, DataType.Float32);
        a.SourceTimestamp.ShouldBe(new DateTimeOffset(2026, 12, 21, 13, 0, 0, TimeSpan.Zero));

        using var seconds = MqttPayload.Parse("""{"v": 1, "ts": 1798203600}""");
        MqttPayloadDecoder.Extract(seconds, new MqttVariableSettings { JsonPath = "$.v", TimestampPath = "$.ts" }, DataType.Float32)
            .SourceTimestamp.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1798203600));

        using var millis = MqttPayload.Parse("""{"v": 1, "ts": 1798203600123}""");
        MqttPayloadDecoder.Extract(millis, new MqttVariableSettings { JsonPath = "$.v", TimestampPath = "$.ts" }, DataType.Float32)
            .SourceTimestamp.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1798203600123));

        using var bad = MqttPayload.Parse("""{"v": 1, "ts": "ontem"}""");
        MqttPayloadDecoder.Extract(bad, new MqttVariableSettings { JsonPath = "$.v", TimestampPath = "$.ts" }, DataType.Float32)
            .Error.ShouldNotBeNull().ShouldContain("Timestamp inválido");
    }

    [Fact]
    public void BinaryPayload_IsNotMistakenForText()
    {
        using var p = MqttPayload.Parse(new byte[] { 0xFF, 0xFE, 0x00, 0x81 });
        p.IsJson.ShouldBeFalse();
        p.JsonError.ShouldNotBeNull().ShouldContain("binário");
    }
}

public sealed class MqttPublicationTests
{
    private static readonly PublicationValue Forno = new(
        "Forno01", "Temperatura", "Linha 1", "°C", VariableValue.FromNumber(850.5), DataQuality.Good,
        new DateTimeOffset(2026, 12, 21, 13, 0, 0, TimeSpan.Zero), 8505);

    [Fact]
    public void Json_FollowsTheSpecExample()
    {
        PublicationPayload.ForJson(Forno).ShouldBe("""{"device":"Forno01","variable":"Temperatura","value":850.5,"unit":"°C","quality":"GOOD","timestamp":"2026-12-21T13:00:00.000Z"}""");
    }

    [Fact]
    public void Value_And_Template_AreCultureInvariant()
    {
        PublicationPayload.ForValue(Forno).ShouldBe("850.5");
        PublicationPayload.ForTemplate("""{"d":"{{device}}","v":{{value}},"q":"{{quality}}","raw":{{raw}}}""", Forno)
            .ShouldBe("""{"d":"Forno01","v":850.5,"q":"GOOD","raw":8505}""");
        var quoted = Forno with { Device = "Forno \"A\"", Value = VariableValue.FromText("ok") };
        PublicationPayload.ForTemplate("""{"d":"{{device}}","v":{{value}}}""", quoted).ShouldBe("""{"d":"Forno \"A\"","v":"ok"}""");
    }

    [Fact]
    public void Grouped_PutsAllVariablesInOneMessage()
    {
        var json = PublicationPayload.ForGroup([Forno, Forno with { Variable = "Pressao", Value = VariableValue.FromNumber(2), Unit = "bar" }], Forno.Timestamp!.Value);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("device").GetString().ShouldBe("Forno01");
        doc.RootElement.GetProperty("values").GetProperty("Pressao").GetProperty("unit").GetString().ShouldBe("bar");
        doc.RootElement.GetProperty("values").GetProperty("Temperatura").GetProperty("value").GetDouble().ShouldBe(850.5);
    }

    [Fact]
    public void Topic_UsesSanitizedPlaceholders() =>
        PublicationTopic.Render("datahub/{group}/{device}/{variable}", "Forno/01", "Temp #1", null).ShouldBe("datahub/geral/Forno_01/Temp _1");

    [Fact]
    public void Validation_RequiresVariablePlaceholder_ForManyVariables_AndForbidsItWhenGrouped()
    {
        var many = new MqttPublication { Name = "x", VariableIds = [Guid.NewGuid(), Guid.NewGuid()], TopicTemplate = "fixo" };
        many.Validate().ShouldContain(e => e.Message.Contains("{variable}", StringComparison.Ordinal));
        var grouped = new MqttPublication { Name = "x", VariableIds = [Guid.NewGuid()], TopicTemplate = "a/{variable}", Format = PublicationPayloadFormat.GroupedJson };
        grouped.Validate().ShouldContain(e => e.Message.Contains("agrupado", StringComparison.Ordinal));
        var ok = new MqttPublication { Name = "x", VariableIds = [Guid.NewGuid()], TopicTemplate = "a/{device}/{variable}" };
        ok.Validate().ShouldBeEmpty();
    }

    [Fact]
    public void LoopGuard_DetectsSameBrokerSubscriptions()
    {
        var device = new Device { Name = "Eco", Protocol = ProtocolType.Mqtt, ConnectionSettingsJson = new MqttDeviceSettings().Write() };
        var variable = new Variable { DeviceId = device.Id, Name = "v", Address = "eco/#" };
        MqttLoopGuard.LoopsBack(null, device, variable, "eco/Eco/v").ShouldBeTrue();
        MqttLoopGuard.LoopsBack(Guid.NewGuid(), device, variable, "eco/Eco/v").ShouldBeFalse();
        MqttLoopGuard.LoopsBack(null, device, variable, "outro/Eco/v").ShouldBeFalse();
        var modbus = new Device { Name = "CLP", Protocol = ProtocolType.ModbusTcp };
        MqttLoopGuard.LoopsBack(null, modbus, new Variable { Address = "HR:0" }, "HR:0").ShouldBeFalse();
    }
}

public sealed class MqttSettingsTests
{
    [Fact]
    public void Broker_Defaults_AreSafe()
    {
        var s = new MqttBrokerSettings();
        s.Enabled.ShouldBeFalse();
        s.AllowAnonymous.ShouldBeFalse();
        s.ListenAddress.ShouldBe("127.0.0.1");
        s.ExposedToNetwork.ShouldBeFalse();
        s.Port.ShouldBe(1883);
        s.TlsPort.ShouldBe(8883);
        (s with { Enabled = true }).Validate().ShouldContain(e => e.Message.Contains("autenticação é obrigatória", StringComparison.Ordinal));
        (s with { ListenAddress = "::1" }).Validate().ShouldContain(e => e.Field == nameof(MqttBrokerSettings.ListenAddress));
        (s with { TlsEnabled = true }).Validate().ShouldContain(e => e.Field == nameof(MqttBrokerSettings.TlsCertificatePath));
    }

    [Fact]
    public void BrokerUser_PermissionsPerTopic()
    {
        var user = new MqttBrokerUser { UserName = "u", PasswordHash = "x", Permissions = [new("linha1/#", true, false), new("status/+", false, true)] };
        user.CanPublish("linha1/forno/temp").ShouldBeTrue();
        user.CanPublish("linha2/forno/temp").ShouldBeFalse();
        user.CanSubscribe("linha1/#").ShouldBeFalse();
        user.CanSubscribe("status/maquina").ShouldBeTrue();
        user.CanSubscribe("status/#").ShouldBeFalse();
    }

    [Fact]
    public void Settings_RoundTripAsJson()
    {
        var s = new MqttBrokerSettings { Enabled = true, Users = [new MqttBrokerUser { UserName = "a", PasswordHash = "h" }] };
        var back = MqttBrokerSettings.Read(s.Write());
        back.Enabled.ShouldBeTrue();
        back.Users.Single().Permissions.Single().Filter.ShouldBe("#");

        var device = new MqttDeviceSettings { ConnectionId = Guid.NewGuid(), Qos = 2 };
        MqttDeviceSettings.Read(device.Write()).ShouldBe(device);
        MqttVariableSettings.Read(null).ValuePath.IsRoot.ShouldBeTrue();
    }

    [Fact]
    public void VariableSettings_WriteRequiresConcreteTopic()
    {
        var wildcard = new Variable { Name = "v", Address = "sensores/+/temp", AllowWrite = true };
        new MqttVariableSettings().Validate(wildcard).ShouldContain(e => e.Message.Contains("tópico de escrita", StringComparison.Ordinal));
        new MqttVariableSettings { WriteTopic = "sensores/1/set" }.Validate(wildcard).ShouldBeEmpty();
        new MqttVariableSettings { WriteTopic = "a/#" }.Validate(wildcard).ShouldContain(e => e.Field == nameof(MqttVariableSettings.WriteTopic));
        var plain = new Variable { Name = "v", Address = "maquina/setpoint", AllowWrite = true };
        new MqttVariableSettings().EffectiveWriteTopic(plain.Address).ShouldBe("maquina/setpoint");
        new MqttVariableSettings { JsonPath = "$..x" }.Validate(plain).ShouldContain(e => e.Field == nameof(MqttVariableSettings.JsonPath));
    }

    [Fact]
    public void Connection_ValidatesHostAndCertificates()
    {
        var c = new MqttConnection { Name = "Nuvem", Host = "mqtt://broker", Port = 0, CaCertificatePath = "ca.pem" };
        var errors = c.Validate().Select(e => e.Field).ToList();
        errors.ShouldContain(nameof(MqttConnection.Host));
        errors.ShouldContain(nameof(MqttConnection.Port));
        errors.ShouldContain(nameof(MqttConnection.UseTls));
        new MqttConnection { Name = "Nuvem", Host = "broker.exemplo.com.br" }.Validate().ShouldBeEmpty();
        new MqttConnection { Name = "x", Host = "h" }.EffectiveClientId("PC-01").ShouldStartWith("codecontrol-datahub-pc-01-");
    }
}

public sealed class MqttRuntimePiecesTests
{
    [Fact]
    public void SubscriptionTable_DispatchesToEveryMatchingConsumer_AndTracksFilters()
    {
        var table = new SubscriptionTable();
        var added = new List<string>();
        var removed = new List<string>();
        table.FilterAdded += (f, _) => added.Add(f);
        table.FilterRemoved += removed.Add;
        var a = new List<string>();
        var b = new List<string>();
        var subA = table.Add("fabrica/#", 0, m => a.Add(m.Topic));
        var subB = table.Add("fabrica/+/temp", 1, m => b.Add(m.Topic));
        var subB2 = table.Add("fabrica/+/temp", 0, _ => throw new InvalidOperationException("consumidor com defeito"));
        added.ShouldBe(["fabrica/#", "fabrica/+/temp"]);

        var errors = 0;
        table.Dispatch(Message("fabrica/forno/temp"), _ => errors++).ShouldBe(2);
        errors.ShouldBe(1);
        a.ShouldBe(["fabrica/forno/temp"]);
        b.ShouldBe(["fabrica/forno/temp"]);

        subB.Dispose();
        removed.ShouldBeEmpty(); // ainda há outro consumidor de fabrica/+/temp
        subB2.Dispose();
        removed.ShouldBe(["fabrica/+/temp"]);
        subA.Dispose();
        table.Filters.ShouldBeEmpty();
    }

    [Fact]
    public void TopicStore_IsBounded()
    {
        var store = new MqttTopicStore(maxTopics: 3, historyPerTopic: 2, maxPayloadChars: 10);
        for (var i = 0; i < 5; i++)
        {
            store.Record(Message($"t/{i}", "0123456789ABCDEF", DateTimeOffset.UtcNow.AddSeconds(i)));
        }

        store.Count.ShouldBe(3);
        store.Topics(null, 10).Select(t => t.Topic).ShouldBe(["t/2", "t/3", "t/4"]);
        store.Record(Message("t/4", "a"));
        store.Record(Message("t/4", "b"));
        var history = store.History("t/4");
        history.Count.ShouldBe(2);
        history[0].Payload.ShouldBe("b");
        store.History("t/3").Single().Truncated.ShouldBeTrue();
        store.Topics("t/3", 10).Single().Topic.ShouldBe("t/3");
    }

    [Fact]
    public void UserProperties_CarryHopsAndOrigin()
    {
        var app = MqttUserProperties.ToApplicationMessage(new MqttOutboundMessage("a/b", [1], 1, true, Hops: 2, Origin: "pc/1"));
        var inbound = MqttUserProperties.ToInbound(app, "c1", DateTimeOffset.UtcNow);
        inbound.Hops.ShouldBe(2);
        inbound.Origin.ShouldBe("pc/1");
        inbound.Retain.ShouldBeTrue();
        MqttUserProperties.ToInbound(MqttUserProperties.ToApplicationMessage(new MqttOutboundMessage("a", [], 0, false)), null, DateTimeOffset.UtcNow).Hops.ShouldBe(0);
    }

    [Fact]
    public void SecretProtector_AesFallback_RoundTripsAndDetectsTampering()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ccdh-secret-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new SecretProtector(dir, useDpapi: false);
            var sealedSecret = protector.Protect("senha do broker");
            sealedSecret.ShouldStartWith("aesgcm:");
            sealedSecret.ShouldNotContain("senha");
            protector.Protect("senha do broker").ShouldNotBe(sealedSecret); // nonce aleatório
            new SecretProtector(dir, useDpapi: false).Unprotect(sealedSecret).ShouldBe("senha do broker");

            var bytes = Convert.FromBase64String(sealedSecret["aesgcm:".Length..]);
            bytes[^1] ^= 0xFF;
            Should.Throw<CryptographicException>(() => protector.Unprotect("aesgcm:" + Convert.ToBase64String(bytes)));
            Should.Throw<CryptographicException>(() => protector.Unprotect("texto-puro"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static MqttInboundMessage Message(string topic, string payload = "1", DateTimeOffset? at = null) =>
        new(topic, System.Text.Encoding.UTF8.GetBytes(payload), 0, false, at ?? DateTimeOffset.UtcNow, 0, null, null);
}
