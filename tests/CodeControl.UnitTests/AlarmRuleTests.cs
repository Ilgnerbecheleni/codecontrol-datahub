using CodeControl.Core.Alarms;

namespace CodeControl.UnitTests;

/// <summary>Regras críticas dos alarmes (etapa 7): histerese, atrasos, reconhecimento e campos das mensagens.</summary>
public sealed class AlarmRuleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);

    private static AlarmDefinition High(double limit = 900, double hysteresis = 0, int onDelay = 0, int offDelay = 0, bool ack = true) => new()
    {
        Name = "Temperatura alta",
        Kind = AlarmKind.High,
        VariableId = Guid.NewGuid(),
        Limit = limit,
        Hysteresis = hysteresis,
        ActivationDelaySeconds = onDelay,
        NormalizationDelaySeconds = offDelay,
        RequiresAcknowledgement = ack,
    };

    private static AlarmTransition? Feed(AlarmTracker t, double value, DateTimeOffset at) =>
        t.Update(AlarmCondition.ForValue(t.Definition, value, t.IsActive), value, at);

    [Fact]
    public void HighActivatesAboveLimitAndHysteresisHoldsUntilBelowBand()
    {
        var t = new AlarmTracker(High(900, hysteresis: 10));
        Feed(t, 900, T0).ShouldBeNull("igual ao limite não ativa (> limite)");
        Feed(t, 901, T0.AddSeconds(1))!.Type.ShouldBe(AlarmEventType.Activated);
        Feed(t, 895, T0.AddSeconds(2)).ShouldBeNull("dentro da histerese continua ativo");
        Feed(t, 890, T0.AddSeconds(3)).ShouldBeNull("limite − histerese ainda não normaliza (precisa ficar abaixo)");
        var normal = Feed(t, 889.9, T0.AddSeconds(4));
        normal!.Type.ShouldBe(AlarmEventType.Normalized);
        normal.Duration.ShouldBe(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void LowUsesHysteresisAbove()
    {
        var d = High(10, hysteresis: 2);
        d.Kind = AlarmKind.Low;
        var t = new AlarmTracker(d);
        Feed(t, 9.9, T0)!.Type.ShouldBe(AlarmEventType.Activated);
        Feed(t, 11.5, T0.AddSeconds(1)).ShouldBeNull();
        Feed(t, 12.1, T0.AddSeconds(2))!.Type.ShouldBe(AlarmEventType.Normalized);
    }

    [Fact]
    public void ActivationDelayIgnoresShortPeaks()
    {
        var t = new AlarmTracker(High(onDelay: 10));
        Feed(t, 950, T0).ShouldBeNull();
        Feed(t, 950, T0.AddSeconds(5)).ShouldBeNull();
        Feed(t, 800, T0.AddSeconds(6)).ShouldBeNull("o pico acabou antes do atraso: não ativa");
        Feed(t, 950, T0.AddSeconds(7)).ShouldBeNull("nova contagem começa do zero");
        Feed(t, 950, T0.AddSeconds(16)).ShouldBeNull();
        Feed(t, 950, T0.AddSeconds(17))!.Type.ShouldBe(AlarmEventType.Activated);
    }

    [Fact]
    public void NormalizationDelayAvoidsChattering()
    {
        var t = new AlarmTracker(High(offDelay: 30));
        Feed(t, 950, T0)!.Type.ShouldBe(AlarmEventType.Activated);
        Feed(t, 800, T0.AddSeconds(10)).ShouldBeNull();
        Feed(t, 950, T0.AddSeconds(20)).ShouldBeNull("voltou antes do atraso: segue ativo, sem novo evento");
        Feed(t, 800, T0.AddSeconds(25)).ShouldBeNull();
        Feed(t, 800, T0.AddSeconds(55))!.Type.ShouldBe(AlarmEventType.Normalized);
    }

    [Fact]
    public void UnknownValueKeepsStateAndCancelsPending()
    {
        var t = new AlarmTracker(High(onDelay: 5));
        Feed(t, 950, T0).ShouldBeNull();
        t.Update(AlarmCondition.ForValue(t.Definition, null, t.IsActive), null, T0.AddSeconds(3)).ShouldBeNull();
        Feed(t, 950, T0.AddSeconds(6)).ShouldBeNull("leitura ruim no meio zerou a contagem: nada é inventado");
        Feed(t, 950, T0.AddSeconds(11))!.Type.ShouldBe(AlarmEventType.Activated);
        t.Update(null, null, T0.AddHours(1)).ShouldBeNull();
        t.IsActive.ShouldBeTrue("sem leitura o alarme não normaliza sozinho");
    }

    [Fact]
    public void AcknowledgementFlow()
    {
        var t = new AlarmTracker(High());
        t.Acknowledge("ana", null, T0).ShouldBeNull("nada para reconhecer");
        Feed(t, 950, T0);
        t.State.ShouldBe(AlarmState.ActiveUnacknowledged);
        Feed(t, 800, T0.AddSeconds(1));
        t.State.ShouldBe(AlarmState.NormalUnacknowledged, "normalizou sem reconhecimento: continua na lista");
        var ack = t.Acknowledge("ana", "verificado no local", T0.AddSeconds(2));
        ack!.User.ShouldBe("ana");
        ack.Comment.ShouldBe("verificado no local");
        t.State.ShouldBeNull("reconhecido e normal: sai da lista");

        Feed(t, 950, T0.AddSeconds(3));
        t.Acknowledge("bia", null, T0.AddSeconds(4));
        t.State.ShouldBe(AlarmState.ActiveAcknowledged);
        t.Acknowledge("bia", null, T0.AddSeconds(5)).ShouldBeNull("já reconhecido");
        Feed(t, 800, T0.AddSeconds(6));
        t.State.ShouldBeNull("reconhecido e depois normalizado: sai da lista");
    }

    [Fact]
    public void WithoutAcknowledgementRequiredNormalLeavesList()
    {
        var t = new AlarmTracker(High(ack: false));
        Feed(t, 950, T0);
        Feed(t, 800, T0.AddSeconds(1));
        t.State.ShouldBeNull();
    }

    [Fact]
    public void RedefineKeepsActiveState()
    {
        var t = new AlarmTracker(High(900));
        Feed(t, 950, T0);
        t.Redefine(High(960));
        t.IsActive.ShouldBeTrue("trocar o limite não zera um alarme ativo");
        Feed(t, 950, T0.AddSeconds(1))!.Type.ShouldBe(AlarmEventType.Normalized, "com o novo limite, 950 já é normal");
    }

    [Theory]
    [InlineData(true, 1, true)]
    [InlineData(true, 0, false)]
    [InlineData(false, 0, true)]
    public void DigitalState(bool alarmWhenOn, double value, bool expected)
    {
        var d = new AlarmDefinition { Kind = AlarmKind.DigitalState, DigitalState = alarmWhenOn };
        AlarmCondition.ForValue(d, value, false).ShouldBe(expected);
    }

    [Fact]
    public void SystemConditions()
    {
        AlarmCondition.ForValue(new AlarmDefinition { Kind = AlarmKind.LowDiskSpace, Limit = 500 }, 400, false).ShouldBe(true);
        AlarmCondition.ForValue(new AlarmDefinition { Kind = AlarmKind.LowDiskSpace, Limit = 500, Hysteresis = 100 }, 550, true).ShouldBe(true);
        AlarmCondition.ForValue(new AlarmDefinition { Kind = AlarmKind.BufferNearLimit, Limit = 80 }, 80, false).ShouldBe(true);
        AlarmCondition.ForValue(new AlarmDefinition { Kind = AlarmKind.Stale, Limit = 30 }, 31, false).ShouldBe(true);
        AlarmCondition.ForValue(new AlarmDefinition { Kind = AlarmKind.High, Limit = 1 }, double.NaN, false).ShouldBeNull();
    }

    [Fact]
    public void ValidationRequiresVariableLimitAndKnownFields()
    {
        var d = new AlarmDefinition { Name = "x", Kind = AlarmKind.High, Message = "Valor {Value} acima de {Limite}" };
        var errors = d.Validate().Select(e => e.Message).ToList();
        errors.ShouldContain("Escolha a variável do alarme.");
        errors.ShouldContain("Informe o limite do alarme.");
        errors.ShouldContain(m => m.Contains("{Limite}", StringComparison.Ordinal));
        new AlarmDefinition { Name = "Forno sem rede", Kind = AlarmKind.CommunicationLoss, DeviceId = Guid.NewGuid() }.Validate().ShouldBeEmpty();
        new AlarmDefinition { Name = "Disco", Kind = AlarmKind.LowDiskSpace, Limit = 1024 }.Validate().ShouldBeEmpty();
    }

    [Fact]
    public void TemplateRendersKnownFieldsAndKeepsUnknown()
    {
        var text = MessageTemplate.Render("Alarme de temperatura alta - {DeviceName}: {Value} {Unit} (limite {Limit}) {Foo}", new Dictionary<string, string?>
        {
            ["DeviceName"] = "Forno 01",
            ["Value"] = "950",
            ["Unit"] = "°C",
            ["Limit"] = "900",
        });
        text.ShouldBe("Alarme de temperatura alta - Forno 01: 950 °C (limite 900) {Foo}");
        MessageTemplate.SingleLine("Assunto\r\nBcc: x@y.com").ShouldBe("Assunto  Bcc: x@y.com");
    }

    [Theory]
    [InlineData("operador@empresa.com.br", true)]
    [InlineData("Operador <op@empresa.com>", false)]
    [InlineData("a@b", false)]
    [InlineData("a@b.com, c@d.com", false)]
    [InlineData("", false)]
    public void EmailValidation(string address, bool ok) => EmailAddress.IsValid(address).ShouldBe(ok);

    [Fact]
    public void EmailSplitAcceptsCommaSemicolonAndLines() =>
        EmailAddress.Split("a@x.com; b@x.com,\nA@x.com\r\nc@x.com").ShouldBe(["a@x.com", "b@x.com", "c@x.com"]);

    [Fact]
    public void SmtpValidationOnlyWhenEnabled()
    {
        new SmtpSettings().Validate().ShouldBeEmpty();
        new SmtpSettings { Enabled = true }.Validate().Count().ShouldBeGreaterThanOrEqualTo(2);
        new SmtpSettings { Enabled = true, Host = "smtp.empresa.com", Port = 587, FromAddress = "datahub@empresa.com" }.Validate().ShouldBeEmpty();
    }
}
