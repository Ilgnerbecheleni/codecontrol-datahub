using System.Globalization;
using System.Text;
using CodeControl.Core.Common;

namespace CodeControl.Core.Reports;

public enum ReportPeriod
{
    LastHour,
    Last8Hours,
    Last24Hours,
    Today,
    Yesterday,
    Last7Days,
    PreviousWeek,
    CurrentMonth,
    PreviousMonth,
}

public enum ReportFormat
{
    Pdf,
    Xlsx,
    Csv,
}

public enum ReportScheduleKind
{
    Manual,
    Daily,
    Weekly,
    Monthly,
}

/// <summary>
/// Relatório programado: quais variáveis, qual período, em que formato e quando gerar. O motor gera o arquivo
/// na pasta de relatórios e, se houver grupo, envia por e-mail como anexo.
/// </summary>
public sealed class ReportDefinition
{
    public const int MaxVariables = 50;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public bool Enabled { get; set; } = true;

    public List<Guid> VariableIds { get; set; } = [];

    public ReportPeriod Period { get; set; } = ReportPeriod.Yesterday;

    public ReportFormat Format { get; set; } = ReportFormat.Pdf;

    /// <summary>Intervalo das linhas (média no PDF, último valor no XLSX/CSV). 0 = automático pelo período.</summary>
    public int IntervalMinutes { get; set; }

    public ReportScheduleKind Schedule { get; set; } = ReportScheduleKind.Daily;

    /// <summary>Horário local de geração, "HH:mm".</summary>
    public string Time { get; set; } = "06:00";

    public DayOfWeek DayOfWeek { get; set; } = DayOfWeek.Monday;

    /// <summary>Dia do mês (1 a 28, para existir em todos os meses).</summary>
    public int DayOfMonth { get; set; } = 1;

    public Guid? NotificationGroupId { get; set; }

    /// <summary>Arquivos gerados por este relatório são apagados depois de tantos dias (0 = nunca).</summary>
    public int KeepDays { get; set; } = 90;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public ReportDefinition Clone()
    {
        var copy = (ReportDefinition)MemberwiseClone();
        copy.VariableIds = [.. VariableIds];
        return copy;
    }

    public IReadOnlyList<Error> Validate()
    {
        var errors = new List<Error>();
        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add(Error.Validation(nameof(Name), "Informe o nome do relatório."));
        }
        else if (Name.Trim().Length > 80)
        {
            errors.Add(Error.Validation(nameof(Name), "O nome deve ter no máximo 80 caracteres."));
        }

        if (VariableIds.Count == 0)
        {
            errors.Add(Error.Validation(nameof(VariableIds), "Escolha ao menos uma variável."));
        }
        else if (VariableIds.Count > MaxVariables)
        {
            errors.Add(Error.Validation(nameof(VariableIds), $"No máximo {MaxVariables} variáveis por relatório."));
        }

        if (IntervalMinutes is < 0 or > 1440)
        {
            errors.Add(Error.Validation(nameof(IntervalMinutes), "O intervalo deve ficar entre 1 e 1440 minutos (0 = automático)."));
        }

        if (Schedule != ReportScheduleKind.Manual && !TryParseTime(Time, out _))
        {
            errors.Add(Error.Validation(nameof(Time), "Horário inválido. Use HH:mm, ex.: 06:00."));
        }

        if (Schedule == ReportScheduleKind.Monthly && DayOfMonth is < 1 or > 28)
        {
            errors.Add(Error.Validation(nameof(DayOfMonth), "Dia do mês entre 1 e 28 (para existir em todos os meses)."));
        }

        if (KeepDays is < 0 or > 3650)
        {
            errors.Add(Error.Validation(nameof(KeepDays), "Guardar de 0 (sempre) a 3650 dias."));
        }

        return errors;
    }

    public static bool TryParseTime(string? text, out TimeSpan time) =>
        TimeSpan.TryParseExact(text?.Trim(), [@"hh\:mm", @"h\:mm"], CultureInfo.InvariantCulture, out time) && time < TimeSpan.FromDays(1);

    public static string PeriodName(ReportPeriod period) => period switch
    {
        ReportPeriod.LastHour => "Última hora",
        ReportPeriod.Last8Hours => "Últimas 8 horas (turno)",
        ReportPeriod.Last24Hours => "Últimas 24 horas",
        ReportPeriod.Today => "Hoje (até a geração)",
        ReportPeriod.Yesterday => "Ontem (dia anterior inteiro)",
        ReportPeriod.Last7Days => "Últimos 7 dias",
        ReportPeriod.PreviousWeek => "Semana anterior (seg–dom)",
        ReportPeriod.CurrentMonth => "Mês atual (até a geração)",
        ReportPeriod.PreviousMonth => "Mês anterior inteiro",
        _ => period.ToString(),
    };

    public static string FormatName(ReportFormat format) => format switch
    {
        ReportFormat.Pdf => "PDF (estatísticas e médias)",
        ReportFormat.Xlsx => "Excel XLSX (linhas por intervalo)",
        ReportFormat.Csv => "CSV (linhas por intervalo)",
        _ => format.ToString(),
    };

    public string DescribeSchedule()
    {
        var culture = CultureInfo.GetCultureInfo("pt-BR");
        return Schedule switch
        {
            ReportScheduleKind.Daily => $"Todo dia às {Time}",
            ReportScheduleKind.Weekly => $"Toda {culture.DateTimeFormat.GetDayName(DayOfWeek)} às {Time}",
            ReportScheduleKind.Monthly => $"Todo dia {DayOfMonth} às {Time}",
            _ => "Só manual",
        };
    }
}

/// <summary>Cálculo de períodos e do próximo horário de geração, no fuso local da máquina.</summary>
public static class ReportPlanner
{
    /// <summary>Período coberto por um relatório gerado em <paramref name="at"/>.</summary>
    public static (DateTimeOffset From, DateTimeOffset To) Range(ReportPeriod period, DateTimeOffset at, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = new DateTimeOffset(local.Date, local.Offset);
        DateTimeOffset Local(DateTime d) => new(d, zone.GetUtcOffset(d));
        return period switch
        {
            ReportPeriod.LastHour => (at.AddHours(-1), at),
            ReportPeriod.Last8Hours => (at.AddHours(-8), at),
            ReportPeriod.Last24Hours => (at.AddDays(-1), at),
            ReportPeriod.Today => (Local(today.Date), at),
            ReportPeriod.Yesterday => (Local(today.Date.AddDays(-1)), Local(today.Date)),
            ReportPeriod.Last7Days => (at.AddDays(-7), at),
            ReportPeriod.PreviousWeek => PreviousWeek(today.Date, Local),
            ReportPeriod.CurrentMonth => (Local(new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified)), at),
            ReportPeriod.PreviousMonth => (Local(new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(-1)), Local(new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified))),
            _ => (at.AddDays(-1), at),
        };
    }

    private static (DateTimeOffset, DateTimeOffset) PreviousWeek(DateTime today, Func<DateTime, DateTimeOffset> local)
    {
        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        var thisMonday = today.AddDays(-daysSinceMonday);
        return (local(thisMonday.AddDays(-7)), local(thisMonday));
    }

    /// <summary>Intervalo automático: ~24 a 200 linhas conforme o período.</summary>
    public static TimeSpan Interval(ReportDefinition report, TimeSpan span)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.IntervalMinutes > 0)
        {
            return TimeSpan.FromMinutes(report.IntervalMinutes);
        }

        return span.TotalHours switch
        {
            <= 1 => TimeSpan.FromMinutes(1),
            <= 8 => TimeSpan.FromMinutes(15),
            <= 26 => TimeSpan.FromHours(1),
            <= 24 * 8 => TimeSpan.FromHours(4),
            _ => TimeSpan.FromDays(1),
        };
    }

    /// <summary>Próximo horário de geração depois de <paramref name="after"/>; nulo para relatórios só manuais.</summary>
    public static DateTimeOffset? NextRun(ReportDefinition report, DateTimeOffset after, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(zone);
        if (!report.Enabled || report.Schedule == ReportScheduleKind.Manual || !ReportDefinition.TryParseTime(report.Time, out var time))
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime.Date;
        for (var i = 0; i < 400; i++)
        {
            var day = local.AddDays(i);
            var matches = report.Schedule switch
            {
                ReportScheduleKind.Daily => true,
                ReportScheduleKind.Weekly => day.DayOfWeek == report.DayOfWeek,
                ReportScheduleKind.Monthly => day.Day == report.DayOfMonth,
                _ => false,
            };
            if (!matches)
            {
                continue;
            }

            var candidate = day + time;
            if (zone.IsInvalidTime(candidate))
            {
                candidate = candidate.AddHours(1); // horário de verão: a hora não existe, gera logo depois
            }

            var at = new DateTimeOffset(candidate, zone.GetUtcOffset(candidate));
            if (at > after)
            {
                return at;
            }
        }

        return null;
    }

    /// <summary>Nome de arquivo seguro: "Nome do relatório 2026-12-22 0600.pdf".</summary>
    public static string FileName(ReportDefinition report, DateTimeOffset at, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(report);
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var sb = new StringBuilder();
        foreach (var c in report.Name.Trim())
        {
            sb.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var name = sb.ToString().Trim().TrimEnd('.');
        if (name.Length == 0)
        {
            name = "Relatório";
        }

        var local = TimeZoneInfo.ConvertTime(at, zone);
        var ext = report.Format switch { ReportFormat.Xlsx => "xlsx", ReportFormat.Csv => "csv", _ => "pdf" };
        return $"{name} {local:yyyy-MM-dd HHmm}.{ext}";
    }
}
