using System.Globalization;
using CodeControl.Desktop.ViewModels.History;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.TickGenerators;

namespace CodeControl.Desktop.Controls;

/// <summary>Cores do tema atual (lidas dos recursos do WPF) no formato do ScottPlot.</summary>
public sealed record ChartTheme(Color Background, Color Data, Color Text, Color Muted, Color Grid)
{
    public static ChartTheme FromResources(System.Windows.ResourceDictionary resources)
    {
        static Color Read(System.Windows.ResourceDictionary r, string key, string fallback) =>
            r[key] is System.Windows.Media.Color c ? Color.FromARGB((uint)((c.A << 24) | (c.R << 16) | (c.G << 8) | c.B)) : Color.FromHex(fallback);

        return new ChartTheme(
            Read(resources, "Color.Surface", "#171D27"),
            Read(resources, "Color.Input", "#131922"),
            Read(resources, "Color.Text", "#F1F5F9"),
            Read(resources, "Color.TextMuted", "#94A3B8"),
            Read(resources, "Color.Border", "#303A49"));
    }
}

/// <summary>
/// Desenha as séries do histórico num <see cref="Plot"/> do ScottPlot. Separado da view para ser usado também na
/// geração de imagens. Um eixo Y por unidade (o primeiro à esquerda, os demais à direita); digitais em eixo 0/1.
/// Intervalos sem registro quebram a linha: o gráfico não liga dois pontos distantes como se houvesse leitura no meio.
/// </summary>
public static class HistoryChartRenderer
{
    public static Crosshair Render(Plot plot, IReadOnlyList<HistorySeriesItem> items, HistoryChartKind kind, bool separateAxes, bool showMinMax, ChartTheme theme)
    {
        ArgumentNullException.ThrowIfNull(plot);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(theme);
        plot.FigureBackground.Color = theme.Background;
        plot.DataBackground.Color = theme.Data;
        plot.Axes.Color(theme.Muted);
        plot.Grid.MajorLineColor = theme.Grid.WithAlpha(0.7);
        plot.Legend.BackgroundColor = theme.Background.WithAlpha(0.92);
        plot.Legend.FontColor = theme.Text;
        plot.Legend.OutlineColor = theme.Grid;
        plot.Legend.IsVisible = false;

        var xAxis = plot.Axes.DateTimeTicksBottom();
        var visible = items.Where(i => i.IsVisible && i.HasData).ToList();
        if (xAxis.TickGenerator is DateTimeAutomatic ticks)
        {
            var span = visible.Count > 0 ? visible.Max(i => i.Xs[^1]) - visible.Min(i => i.Xs[0]) : 0;
            ticks.LabelFormatter = span < 1
                ? d => d.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : d => d.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
        }

        // Um eixo por unidade (ordem de aparição). Sem "eixo por unidade", tudo no esquerdo.
        var groups = items.Where(i => i.HasData).Select(i => separateAxes ? i.AxisKey : string.Empty).Distinct().ToList();
        var axes = new Dictionary<string, IYAxis>();
        for (var g = 0; g < groups.Count; g++)
        {
            IYAxis axis = g switch
            {
                0 => plot.Axes.Left,
                1 => plot.Axes.Right,
                _ => plot.Axes.AddRightAxis(),
            };
            axes[groups[g]] = axis;
            var first = items.First(i => (separateAxes ? i.AxisKey : string.Empty) == groups[g]);
            axis.Label.Text = !separateAxes ? string.Empty : first.Series.IsDigital ? "Digital (0/1)" : first.UnitText;
            axis.Label.FontSize = 12;
            axis.Label.Bold = false;
            plot.Axes.Color(axis, groups.Count > 1 ? Color.FromHex(first.Color) : theme.Muted);
        }

        foreach (var item in visible)
        {
            var axis = axes[separateAxes ? item.AxisKey : string.Empty];
            var color = Color.FromHex(item.Color);
            var points = item.Series.Points;
            var step = item.Series.IsDigital || kind == HistoryChartKind.Step;
            if (kind == HistoryChartKind.Bars && !item.Series.IsDigital)
            {
                var width = BarWidth(item);
                var bars = plot.Add.Bars(item.Xs, points.Select(p => p.Avg).ToArray());
                bars.Axes.YAxis = axis;
                bars.LegendText = item.Title;
                foreach (var bar in bars.Bars)
                {
                    bar.FillColor = color.WithAlpha(0.85);
                    bar.LineWidth = 0;
                    bar.Size = width;
                }

                continue;
            }

            var first = true;
            foreach (var (start, end) in Segments(item))
            {
                var xs = item.Xs[start..end];
                var ys = points.Skip(start).Take(end - start).Select(p => p.Avg).ToArray();
                if (showMinMax && !step && item.Series.BucketMs > 0 && kind != HistoryChartKind.Area)
                {
                    var band = plot.Add.FillY(xs, points.Skip(start).Take(end - start).Select(p => p.Min).ToArray(), points.Skip(start).Take(end - start).Select(p => p.Max).ToArray());
                    band.FillColor = color.WithAlpha(0.16);
                    band.LineWidth = 0;
                    band.Axes.YAxis = axis;
                }

                var scatter = plot.Add.Scatter(xs, ys, color);
                scatter.Axes.YAxis = axis;
                scatter.LineWidth = 1.8f;
                scatter.MarkerSize = xs.Length <= 60 && !step ? 5 : 0;
                if (step)
                {
                    scatter.ConnectStyle = ConnectStyle.StepHorizontal;
                }

                if (kind == HistoryChartKind.Area && !step)
                {
                    scatter.FillY = true;
                    scatter.FillYColor = color.WithAlpha(0.22);
                    scatter.FillYValue = Math.Min(0, ys.Min());
                }

                if (first)
                {
                    scatter.LegendText = item.Title;
                    first = false;
                }
            }
        }

        plot.Axes.AutoScale();
        foreach (var (key, axis) in axes)
        {
            if (key == "\u0001digital" || (!separateAxes && visible.Count > 0 && visible.All(v => v.Series.IsDigital)))
            {
                plot.Axes.SetLimitsY(-0.15, 1.15, axis);
            }
        }

        var cross = plot.Add.Crosshair(0, 0);
        cross.IsVisible = false;
        cross.EnableAutoscale = false;
        cross.HorizontalLine.IsVisible = false;
        cross.LineColor = theme.Text.WithAlpha(0.55);
        cross.LinePattern = LinePattern.Dashed;
        return cross;
    }

    /// <summary>Trechos contínuos: quebra onde o intervalo entre pontos passa de 3× o espaçamento típico (ou 2,5 intervalos de agregação).</summary>
    public static IEnumerable<(int Start, int End)> Segments(HistorySeriesItem item)
    {
        var xs = item.Xs;
        if (xs.Length == 0)
        {
            yield break;
        }

        // Digital mantém o último estado até a próxima mudança (gravação por mudança): não quebra.
        if (item.Series.IsDigital)
        {
            yield return (0, xs.Length);
            yield break;
        }

        var gaps = new double[Math.Max(0, xs.Length - 1)];
        for (var i = 1; i < xs.Length; i++)
        {
            gaps[i - 1] = xs[i] - xs[i - 1];
        }

        double typical;
        if (gaps.Length == 0)
        {
            typical = 0;
        }
        else
        {
            var sorted = (double[])gaps.Clone();
            Array.Sort(sorted);
            typical = sorted[sorted.Length / 2];
        }

        var bucketDays = item.Series.BucketMs / 86_400_000.0;
        var limit = Math.Max(typical * 3, bucketDays * 2.5);
        var start = 0;
        for (var i = 0; i < gaps.Length; i++)
        {
            if (limit > 0 && gaps[i] > limit)
            {
                yield return (start, i + 1);
                start = i + 1;
            }
        }

        yield return (start, xs.Length);
    }

    private static double BarWidth(HistorySeriesItem item)
    {
        if (item.Series.BucketMs > 0)
        {
            return item.Series.BucketMs / 86_400_000.0 * 0.8;
        }

        var xs = item.Xs;
        if (xs.Length < 2)
        {
            return 1.0 / 86_400 * 0.8; // 1 s
        }

        var gaps = new double[xs.Length - 1];
        for (var i = 1; i < xs.Length; i++)
        {
            gaps[i - 1] = xs[i] - xs[i - 1];
        }

        Array.Sort(gaps);
        return Math.Max(gaps[gaps.Length / 2] * 0.8, 1e-9);
    }
}
