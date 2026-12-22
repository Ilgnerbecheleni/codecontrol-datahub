using CodeControl.Core.Calculations;
using CodeControl.Core.Values;
using Shouldly;

namespace CodeControl.UnitTests;

public sealed class CalculatedExpressionTests
{
    private sealed class Ctx(Dictionary<string, CalculationInput> values, ICalculationState? state = null, DateTimeOffset? now = null) : ICalculationContext
    {
        public DateTimeOffset Now { get; set; } = now ?? DateTimeOffset.UnixEpoch;

        public ICalculationState State { get; } = state ?? new CalculationState();

        public CalculationInput Read(string reference) => values.TryGetValue(reference, out var v) ? v : new CalculationInput(null, DataQuality.Bad);
    }

    private static double? Eval(string text, Dictionary<string, CalculationInput>? values = null) =>
        CalculatedExpression.Parse(text).Evaluate(new Ctx(values ?? [])).Value;

    private static CalculationInput Good(double v) => new(v, DataQuality.Good);

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("(1 + 2) * 3", 9)]
    [InlineData("2 ^ 3 ^ 2", 512)]
    [InlineData("-2 ^ 2", 4)]
    [InlineData("10 % 4", 2)]
    [InlineData("7 / 2", 3.5)]
    [InlineData("1.5e2", 150)]
    [InlineData("3 > 2 && 1 < 0", 0)]
    [InlineData("3 > 2 ou 1 < 0", 1)]
    [InlineData("não (2 = 2)", 0)]
    [InlineData("2 <> 3", 1)]
    [InlineData("se(5 >= 5; 10; 20)", 10)]
    [InlineData("if(0, 10, 20)", 20)]
    [InlineData("media(1; 2; 3; 6)", 3)]
    [InlineData("min(4, 2, 8) + max(4, 2, 8)", 10)]
    [InlineData("arred(2.345; 2)", 2.35)]
    [InlineData("limitar(150; 0; 100)", 100)]
    [InlineData("raiz(16) + abs(-1) + piso(1.9) + teto(1.1)", 8)]
    [InlineData("verdadeiro + true + falso", 2)]
    public void Evaluates_Operators_AndFunctions(string text, double expected) => Eval(text)!.Value.ShouldBe(expected, 1e-9);

    [Fact]
    public void References_UseTheReadValues_AndCollectNames()
    {
        var e = CalculatedExpression.Parse("[Tensão L1] * [Corrente] / 1000 + [Tensão L1] * 0");
        e.References.ShouldBe(["Tensão L1", "Corrente"]);
        e.Evaluate(new Ctx(new() { ["Tensão L1"] = Good(220), ["Corrente"] = Good(50) })).Value.ShouldBe(11);
    }

    [Theory]
    [InlineData("", "Informe")]
    [InlineData("1 +", "terminou")]
    [InlineData("(1 + 2", "parêntese")]
    [InlineData("[Temp", "colchete")]
    [InlineData("Temp * 2", "colchetes")]
    [InlineData("system(1)", "desconhecida")]
    [InlineData("se(1; 2)", "Argumentos")]
    [InlineData("1 2", "inesperado")]
    [InlineData("1,5 * 2", "inesperado")]
    [InlineData("1 # 2", "Caractere")]
    public void SyntaxErrors_AreReportedInPortuguese(string text, string fragment)
    {
        CalculatedExpression.TryParse(text, out _, out var error).ShouldBeFalse();
        error!.ShouldContain(fragment, Case.Insensitive);
    }

    [Fact]
    public void DeepNesting_IsRejected_InsteadOfOverflowingTheStack()
    {
        var text = new string('(', 200) + "1" + new string(')', 200);
        CalculatedExpression.TryParse(text, out _, out var error).ShouldBeFalse();
        error!.ShouldContain("aninhada");
    }

    [Fact]
    public void BadInput_GivesNoValue_AndStaleInput_GivesUncertain()
    {
        var e = CalculatedExpression.Parse("[A] + [B]");
        var bad = e.Evaluate(new Ctx(new() { ["A"] = Good(1), ["B"] = new(null, DataQuality.Bad) }));
        bad.Value.ShouldBeNull("não inventa valor (seção 17)");
        bad.Message!.ShouldContain("[B]");

        var stale = e.Evaluate(new Ctx(new() { ["A"] = Good(1), ["B"] = new(2, DataQuality.Stale) }));
        stale.Value.ShouldBe(3);
        stale.Quality.ShouldBe(DataQuality.Uncertain);
    }

    [Fact]
    public void Conditional_OnlyReadsTheChosenBranch()
    {
        var result = CalculatedExpression.Parse("se([Modo] = 1; [Sensor A]; [Sensor B])")
            .Evaluate(new Ctx(new() { ["Modo"] = Good(1), ["Sensor A"] = Good(42), ["Sensor B"] = new(null, DataQuality.Disconnected) }));
        result.Value.ShouldBe(42);
        result.Quality.ShouldBe(DataQuality.Good);
    }

    [Fact]
    public void DivisionByZero_IsBad_NotInfinity()
    {
        var result = CalculatedExpression.Parse("[A] / [B]").Evaluate(new Ctx(new() { ["A"] = Good(1), ["B"] = Good(0) }));
        result.Value.ShouldBeNull();
        result.Message!.ShouldContain("zero");
    }

    [Fact]
    public void Counter_CountsRisingEdges_AndHourMeterAccumulatesOnTime()
    {
        var state = new CalculationState();
        var values = new Dictionary<string, CalculationInput>();
        var ctx = new Ctx(values, state);
        var counter = CalculatedExpression.Parse("contador([Bomba])");
        var hours = CalculatedExpression.Parse("horimetro([Bomba])");
        counter.IsStateful.ShouldBeTrue();
        var hoursState = new CalculationState();

        double Step(bool on, int minutes)
        {
            values["Bomba"] = Good(on ? 1 : 0);
            ctx.Now = DateTimeOffset.UnixEpoch.AddMinutes(minutes);
            hours.Evaluate(new Ctx(values, hoursState, ctx.Now));
            return counter.Evaluate(ctx).Value!.Value;
        }

        Step(true, 0).ShouldBe(0, "ligada desde o início não é uma partida observada");
        Step(false, 30).ShouldBe(0);
        Step(true, 40).ShouldBe(1);
        Step(true, 50).ShouldBe(1);
        Step(false, 70).ShouldBe(1);
        Step(true, 80).ShouldBe(2);

        // Ligada 0–30 e 40–70 = 60 min.
        hours.Evaluate(new Ctx(values, hoursState, DateTimeOffset.UnixEpoch.AddMinutes(80))).Value!.Value.ShouldBe(1.0, 1e-9);
    }

    [Fact]
    public void References_ResolveByNameOrDevice_AndDetectCycles()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var refs = new CalculatedReferences(
        [
            new ReferenceCandidate(t1, "Forno 1", "Temperatura"),
            new ReferenceCandidate(t2, "Forno 2", "Temperatura"),
            new ReferenceCandidate(a, "Cálculos", "A", "[B] + 1"),
            new ReferenceCandidate(b, "Cálculos", "B", "[C] * 2"),
            new ReferenceCandidate(c, "Cálculos", "C", "[Forno 1/Temperatura]"),
        ]);

        refs.Resolve("Forno 2/Temperatura").Variable!.VariableId.ShouldBe(t2);
        refs.Resolve("Temperatura").Error!.ShouldContain("mais de um dispositivo");
        refs.Resolve("Pressão").Error!.ShouldContain("não existe");

        refs.Validate(c, CalculatedExpression.Parse("[Forno 1/Temperatura] + [Forno 2/Temperatura]")).ShouldBeEmpty();
        refs.Validate(c, CalculatedExpression.Parse("[A] + 1"))[0].ShouldContain("circular");
        refs.Validate(a, CalculatedExpression.Parse("[A] * 2"))[0].ShouldContain("própria");

        var order = CalculatedReferences.Order(new Dictionary<Guid, IReadOnlyList<Guid>> { [a] = [b], [b] = [c], [c] = [t1] });
        order.ShouldBe([c, b, a]);
    }
}
