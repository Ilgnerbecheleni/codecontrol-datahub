using CodeControl.Core.Reports;
using Shouldly;

namespace CodeControl.UnitTests;

/// <summary>Períodos, próximos horários e validação dos relatórios programados (etapa 8).</summary>
public sealed class ReportPlannerTests
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    // 22/12/2026 (terça-feira) 06:00 em São Paulo (UTC-3).
    private static readonly DateTimeOffset At = new(2026, 12, 22, 6, 0, 0, TimeSpan.FromHours(-3));

    private static ReportDefinition Valid() => new() { Name = "Turno", VariableIds = [Guid.NewGuid()] };

    [Fact]
    public void Yesterday_IsTheWholePreviousLocalDay()
    {
        var (from, to) = ReportPlanner.Range(ReportPeriod.Yesterday, At, SaoPaulo);
        from.ShouldBe(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.FromHours(-3)));
        to.ShouldBe(new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.FromHours(-3)));
    }

    [Fact]
    public void PreviousWeek_GoesFromMondayToMonday()
    {
        var (from, to) = ReportPlanner.Range(ReportPeriod.PreviousWeek, At, SaoPaulo);
        from.ShouldBe(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.FromHours(-3)));
        to.ShouldBe(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.FromHours(-3)));
        from.DayOfWeek.ShouldBe(DayOfWeek.Monday);
    }

    [Fact]
    public void PreviousMonth_AndRollingPeriods()
    {
        var (from, to) = ReportPlanner.Range(ReportPeriod.PreviousMonth, At, SaoPaulo);
        from.ShouldBe(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(-3)));
        to.ShouldBe(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(-3)));
        ReportPlanner.Range(ReportPeriod.Last8Hours, At, SaoPaulo).ShouldBe((At.AddHours(-8), At));
        ReportPlanner.Range(ReportPeriod.Today, At, SaoPaulo).From.ShouldBe(new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.FromHours(-3)));
    }

    [Fact]
    public void NextRun_Daily_Weekly_Monthly_AndManual()
    {
        var r = Valid();
        r.Schedule = ReportScheduleKind.Daily;
        r.Time = "06:00";
        ReportPlanner.NextRun(r, At, SaoPaulo).ShouldBe(At.AddDays(1)); // exatamente no horário: o próximo é amanhã
        ReportPlanner.NextRun(r, At.AddMinutes(-1), SaoPaulo).ShouldBe(At);

        r.Schedule = ReportScheduleKind.Weekly;
        r.DayOfWeek = DayOfWeek.Monday;
        ReportPlanner.NextRun(r, At, SaoPaulo).ShouldBe(new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.FromHours(-3)));

        r.Schedule = ReportScheduleKind.Monthly;
        r.DayOfMonth = 1;
        ReportPlanner.NextRun(r, At, SaoPaulo).ShouldBe(new DateTimeOffset(2027, 1, 1, 6, 0, 0, TimeSpan.FromHours(-3)));

        r.Schedule = ReportScheduleKind.Manual;
        ReportPlanner.NextRun(r, At, SaoPaulo).ShouldBeNull();
        r.Schedule = ReportScheduleKind.Daily;
        r.Enabled = false;
        ReportPlanner.NextRun(r, At, SaoPaulo).ShouldBeNull();
    }

    [Fact]
    public void AutomaticInterval_FollowsThePeriodLength()
    {
        var r = Valid();
        ReportPlanner.Interval(r, TimeSpan.FromHours(1)).ShouldBe(TimeSpan.FromMinutes(1));
        ReportPlanner.Interval(r, TimeSpan.FromHours(24)).ShouldBe(TimeSpan.FromHours(1));
        ReportPlanner.Interval(r, TimeSpan.FromDays(31)).ShouldBe(TimeSpan.FromDays(1));
        r.IntervalMinutes = 15;
        ReportPlanner.Interval(r, TimeSpan.FromDays(31)).ShouldBe(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void FileName_IsSafe_AndCarriesTheLocalTime()
    {
        var r = Valid();
        r.Name = "Linha 1: forno/esteira?";
        r.Format = ReportFormat.Xlsx;
        var name = ReportPlanner.FileName(r, At, SaoPaulo);
        name.ShouldBe("Linha 1_ forno_esteira_ 2026-12-22 0600.xlsx");
        name.IndexOfAny(Path.GetInvalidFileNameChars()).ShouldBe(-1);
    }

    [Theory]
    [InlineData("", 1, "06:00", 1, 0)]
    [InlineData("Ok", 0, "06:00", 1, 0)]
    [InlineData("Ok", 1, "25:00", 1, 0)]
    [InlineData("Ok", 1, "06:00", 31, 0)]
    [InlineData("Ok", 1, "06:00", 1, 2000)]
    public void Validate_RejectsInvalidDefinitions(string name, int variables, string time, int dayOfMonth, int interval)
    {
        var r = new ReportDefinition
        {
            Name = name,
            VariableIds = [.. Enumerable.Range(0, variables).Select(_ => Guid.NewGuid())],
            Time = time,
            Schedule = ReportScheduleKind.Monthly,
            DayOfMonth = dayOfMonth,
            IntervalMinutes = interval,
        };
        r.Validate().ShouldNotBeEmpty();
        Valid().Validate().ShouldBeEmpty();
    }
}
