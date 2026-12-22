using System.Globalization;
using System.Text.RegularExpressions;
using CodeControl.Core.Common;
using CodeControl.Core.Storage;

namespace CodeControl.Core.Dashboards;

/// <summary>Componentes de dashboard (seção 21). A lista de alarmes chega com o módulo de alarmes (etapa 7).</summary>
public enum WidgetKind
{
    NumericIndicator,
    DigitalIndicator,
    Gauge,
    ProgressBar,
    Tank,
    Thermometer,
    RealtimeChart,
    HistoryChart,
    VariableTable,
    Text,
    Image,
    CommunicationIndicator,
    HourMeter,
    Counter,
}

/// <summary>Cor condicional: quando o valor atende à condição, o componente usa <see cref="Color"/>. A primeira regra que bate vence.</summary>
public sealed record ColorRule(ConditionOperator Operator, double Value, string Color)
{
    public bool Matches(double value) => Operator switch
    {
        ConditionOperator.GreaterThan => value > Value,
        ConditionOperator.GreaterOrEqual => value >= Value,
        ConditionOperator.LessThan => value < Value,
        ConditionOperator.LessOrEqual => value <= Value,
        ConditionOperator.Equal => Math.Abs(value - Value) < 1e-9,
        ConditionOperator.NotEqual => Math.Abs(value - Value) >= 1e-9,
        _ => false,
    };
}

/// <summary>Um componente posicionado na área de desenho (coordenadas lógicas de <see cref="Dashboard.CanvasWidth"/> × <see cref="Dashboard.CanvasHeight"/>).</summary>
public sealed class DashboardWidget
{
    public const double MinSize = 40;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public WidgetKind Kind { get; set; }

    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; } = 240;

    public double Height { get; set; } = 140;

    public string Title { get; set; } = string.Empty;

    /// <summary>Variável principal (indicadores, gauge, tanque, gráficos de uma série, horímetro, contador).</summary>
    public Guid? VariableId { get; set; }

    /// <summary>Variáveis extras (tabela e gráficos com várias séries).</summary>
    public List<Guid> VariableIds { get; set; } = [];

    /// <summary>Dispositivo do indicador de comunicação.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>Unidade exibida; vazio = a da variável.</summary>
    public string? Unit { get; set; }

    public double? Min { get; set; }

    public double? Max { get; set; }

    /// <summary>Casas decimais; nulo = as da variável.</summary>
    public int? Decimals { get; set; }

    public double FontSize { get; set; } = 28;

    /// <summary>Cor principal (#RRGGBB).</summary>
    public string Color { get; set; } = "#2684FF";

    /// <summary>Cor de fundo do cartão; nulo = a do tema.</summary>
    public string? BackgroundColor { get; set; }

    public List<ColorRule> ColorRules { get; set; } = [];

    /// <summary>Texto livre (componente Texto) ou rótulos de estado "ligado|desligado" do indicador digital.</summary>
    public string? Text { get; set; }

    public string? OffText { get; set; }

    /// <summary>Arquivo de imagem guardado na pasta de dados (componente Imagem). Só o nome do arquivo, nunca um caminho.</summary>
    public string? ImageFile { get; set; }

    /// <summary>Janela dos gráficos e do horímetro, em minutos.</summary>
    public int PeriodMinutes { get; set; } = 60;

    public DashboardWidget Clone() => new()
    {
        Kind = Kind,
        X = X + 20,
        Y = Y + 20,
        Width = Width,
        Height = Height,
        Title = Title,
        VariableId = VariableId,
        VariableIds = [.. VariableIds],
        DeviceId = DeviceId,
        Unit = Unit,
        Min = Min,
        Max = Max,
        Decimals = Decimals,
        FontSize = FontSize,
        Color = Color,
        BackgroundColor = BackgroundColor,
        ColorRules = [.. ColorRules],
        Text = Text,
        OffText = OffText,
        ImageFile = ImageFile,
        PeriodMinutes = PeriodMinutes,
    };

    /// <summary>Cor efetiva para um valor: primeira regra condicional que bate, senão a cor principal.</summary>
    public string ColorFor(double? value)
    {
        if (value is { } v && double.IsFinite(v))
        {
            foreach (var rule in ColorRules)
            {
                if (rule.Matches(v))
                {
                    return rule.Color;
                }
            }
        }

        return Color;
    }

    public static bool UsesVariable(WidgetKind kind) => kind is not (WidgetKind.Text or WidgetKind.Image or WidgetKind.CommunicationIndicator or WidgetKind.VariableTable);

    public static bool UsesRange(WidgetKind kind) => kind is WidgetKind.Gauge or WidgetKind.ProgressBar or WidgetKind.Tank or WidgetKind.Thermometer;
}

/// <summary>Um dashboard: nome, área de desenho e componentes. Guardado como documento JSON no banco de configurações.</summary>
public sealed partial class Dashboard
{
    public const int MaxNameLength = 80;
    public const int MaxWidgets = 120;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public int SortOrder { get; set; }

    /// <summary>Tamanho lógico da área de desenho; na visualização tudo é escalado para caber na tela.</summary>
    public double CanvasWidth { get; set; } = 1600;

    public double CanvasHeight { get; set; } = 900;

    /// <summary>Participa da rotação automática entre dashboards.</summary>
    public bool IncludeInRotation { get; set; } = true;

    public List<DashboardWidget> Widgets { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return Error.Validation(nameof(Name), "Informe o nome do dashboard.");
        }
        else if (Name.Length > MaxNameLength)
        {
            yield return Error.Validation(nameof(Name), $"O nome pode ter até {MaxNameLength} caracteres.");
        }

        if (CanvasWidth is < 640 or > 7680 || CanvasHeight is < 360 or > 4320)
        {
            yield return Error.Validation(nameof(CanvasWidth), "A área de desenho deve ter entre 640×360 e 7680×4320.");
        }

        if (Widgets.Count > MaxWidgets)
        {
            yield return Error.Validation(nameof(Widgets), $"Um dashboard pode ter até {MaxWidgets} componentes.");
        }

        foreach (var w in Widgets)
        {
            var label = string.IsNullOrWhiteSpace(w.Title) ? w.Kind.ToString() : w.Title;
            if (!Enum.IsDefined(w.Kind))
            {
                yield return Error.Validation(nameof(Widgets), "Tipo de componente desconhecido.");
            }

            if (w.Width < DashboardWidget.MinSize || w.Height < DashboardWidget.MinSize || w.X < 0 || w.Y < 0
                || w.X + w.Width > CanvasWidth + 0.5 || w.Y + w.Height > CanvasHeight + 0.5)
            {
                yield return Error.Validation(nameof(Widgets), $"O componente \"{label}\" está fora da área de desenho.");
            }

            if (w.Title.Length > 120)
            {
                yield return Error.Validation(nameof(Widgets), $"O título de \"{label[..40]}…\" passa de 120 caracteres.");
            }

            if (DashboardWidget.UsesVariable(w.Kind) && w.VariableId is null)
            {
                yield return Error.Validation(nameof(Widgets), $"Escolha a variável do componente \"{label}\".");
            }

            if (w.Kind == WidgetKind.VariableTable && w.VariableIds.Count == 0)
            {
                yield return Error.Validation(nameof(Widgets), $"Escolha ao menos uma variável para a tabela \"{label}\".");
            }

            if (w.Kind == WidgetKind.CommunicationIndicator && w.DeviceId is null)
            {
                yield return Error.Validation(nameof(Widgets), $"Escolha o dispositivo do indicador \"{label}\".");
            }

            if (w.Kind == WidgetKind.Image && (string.IsNullOrWhiteSpace(w.ImageFile) || !SafeFileName().IsMatch(w.ImageFile)))
            {
                yield return Error.Validation(nameof(Widgets), $"Escolha a imagem do componente \"{label}\".");
            }

            if (DashboardWidget.UsesRange(w.Kind) && w.Min is { } min && w.Max is { } max && max <= min)
            {
                yield return Error.Validation(nameof(Widgets), $"Em \"{label}\", o máximo precisa ser maior que o mínimo.");
            }

            if (w.Decimals is < 0 or > 6)
            {
                yield return Error.Validation(nameof(Widgets), $"Em \"{label}\", use de 0 a 6 casas decimais.");
            }

            if (w.FontSize is < 8 or > 160)
            {
                yield return Error.Validation(nameof(Widgets), $"Em \"{label}\", o tamanho da fonte deve ficar entre 8 e 160.");
            }

            if (w.PeriodMinutes is < 1 or > 60 * 24 * 31)
            {
                yield return Error.Validation(nameof(Widgets), $"Em \"{label}\", o período deve ficar entre 1 minuto e 31 dias.");
            }

            foreach (var color in w.ColorRules.Select(r => r.Color).Append(w.Color).Concat(w.BackgroundColor is null ? [] : [w.BackgroundColor]))
            {
                if (!IsColor(color))
                {
                    yield return Error.Validation(nameof(Widgets), $"Em \"{label}\", a cor \"{color}\" não está no formato #RRGGBB.");
                }
            }
        }
    }

    public static bool IsColor(string? value) => value is not null && HexColor().IsMatch(value);

    public static string FormatNumber(double value, int decimals) => value.ToString("N" + Math.Clamp(decimals, 0, 6), CultureInfo.CurrentCulture);

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    [GeneratedRegex(@"^[0-9a-f]{32}\.(png|jpg|jpeg)$")]
    private static partial Regex SafeFileName();
}
