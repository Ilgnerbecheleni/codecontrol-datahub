using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CodeControl.Desktop.Controls;

/// <summary>Base dos desenhos dos dashboards: propriedades que só pedem um novo OnRender.</summary>
public abstract class DashboardVisual : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(
        nameof(Fraction), typeof(double), typeof(DashboardVisual), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(DashboardVisual), new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Brush), typeof(DashboardVisual), new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HasValueProperty = DependencyProperty.Register(
        nameof(HasValue), typeof(bool), typeof(DashboardVisual), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Posição do valor entre o mínimo e o máximo (0 a 1, já limitada).</summary>
    public double Fraction
    {
        get => (double)GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush Track
    {
        get => (Brush)GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    /// <summary>Sem valor válido (variável sem leitura), o preenchimento não é desenhado: nada de valor inventado.</summary>
    public bool HasValue
    {
        get => (bool)GetValue(HasValueProperty);
        set => SetValue(HasValueProperty, value);
    }

    protected double SafeFraction => HasValue && double.IsFinite(Fraction) ? Math.Clamp(Fraction, 0, 1) : 0;

    protected static Pen RoundPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }
}

/// <summary>Gauge em arco de 240°.</summary>
public sealed class GaugeArc : DashboardVisual
{
    private const double Sweep = 240;

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var dc = drawingContext;
        var size = Math.Min(ActualWidth, ActualHeight * 1.15);
        if (size < 20)
        {
            return;
        }

        var thickness = Math.Max(6, size * 0.09);
        var radius = (size / 2) - (thickness / 2) - 2;
        var center = new Point(ActualWidth / 2, (ActualHeight / 2) + (radius * 0.12));
        dc.DrawGeometry(null, RoundPen(Track, thickness), Arc(center, radius, 0, Sweep));
        var f = SafeFraction;
        if (HasValue && f > 0.001)
        {
            dc.DrawGeometry(null, RoundPen(Fill, thickness), Arc(center, radius, 0, Sweep * f));
        }
    }

    /// <summary>Arco a partir de 150° (canto inferior esquerdo), no sentido horário.</summary>
    private static StreamGeometry Arc(Point c, double r, double from, double sweep)
    {
        static Point At(Point c, double r, double deg)
        {
            var rad = (150 + deg) * Math.PI / 180;
            return new Point(c.X + (r * Math.Cos(rad)), c.Y + (r * Math.Sin(rad)));
        }

        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(At(c, r, from), false, false);
            ctx.ArcTo(At(c, r, from + sweep), new Size(r, r), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }

        g.Freeze();
        return g;
    }
}

public enum LevelShape
{
    Bar,
    Tank,
    Thermometer,
}

/// <summary>Barra de progresso horizontal, tanque (vertical, cantos arredondados) ou termômetro (tubo + bulbo).</summary>
public sealed class LevelIndicator : DashboardVisual
{
    public static readonly DependencyProperty ShapeProperty = DependencyProperty.Register(
        nameof(Shape), typeof(LevelShape), typeof(LevelIndicator), new FrameworkPropertyMetadata(LevelShape.Bar, FrameworkPropertyMetadataOptions.AffectsRender));

    public LevelShape Shape
    {
        get => (LevelShape)GetValue(ShapeProperty);
        set => SetValue(ShapeProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var dc = drawingContext;
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 8 || h < 8)
        {
            return;
        }

        var f = SafeFraction;
        switch (Shape)
        {
            case LevelShape.Bar:
            {
                var bar = new Rect(0, 0, w, h);
                var radius = Math.Min(h / 2, 8);
                dc.DrawRoundedRectangle(Track, null, bar, radius, radius);
                if (HasValue && f > 0)
                {
                    dc.PushClip(new RectangleGeometry(bar, radius, radius));
                    dc.DrawRectangle(Fill, null, new Rect(0, 0, w * f, h));
                    dc.Pop();
                }

                break;
            }

            case LevelShape.Tank:
            {
                var tank = new Rect(1, 1, w - 2, h - 2);
                var radius = Math.Min(w, h) * 0.12;
                var outline = new Pen(Track, 2);
                outline.Freeze();
                dc.PushClip(new RectangleGeometry(tank, radius, radius));
                dc.DrawRectangle(Track.CloneCurrentValue() is { } t ? Fade(t, 0.35) : Track, null, tank);
                if (HasValue && f > 0)
                {
                    dc.DrawRectangle(Fill, null, new Rect(tank.X, tank.Bottom - (tank.Height * f), tank.Width, tank.Height * f));
                }

                dc.Pop();
                dc.DrawRoundedRectangle(null, outline, tank, radius, radius);
                for (var i = 1; i < 4; i++)
                {
                    var y = tank.Bottom - (tank.Height * i / 4);
                    dc.DrawLine(outline, new Point(tank.Right - (tank.Width * 0.18), y), new Point(tank.Right - 2, y));
                }

                break;
            }

            case LevelShape.Thermometer:
            {
                var tube = Math.Max(8, Math.Min(w * 0.32, h * 0.16));
                var bulb = tube * 1.9;
                var cx = w / 2;
                var bulbCenter = new Point(cx, h - (bulb / 2) - 1);
                var top = tube / 2;
                var bottom = bulbCenter.Y;
                var tubeRect = new Rect(cx - (tube / 2), top - (tube / 2), tube, bottom - top + (tube / 2));
                dc.DrawRoundedRectangle(Track, null, tubeRect, tube / 2, tube / 2);
                dc.DrawEllipse(Track, null, bulbCenter, bulb / 2, bulb / 2);
                if (HasValue)
                {
                    var inner = tube * 0.55;
                    var span = bottom - top;
                    var fillTop = bottom - (span * f);
                    dc.DrawRoundedRectangle(Fill, null, new Rect(cx - (inner / 2), fillTop, inner, bottom - fillTop + 1), inner / 2, inner / 2);
                    dc.DrawEllipse(Fill, null, bulbCenter, bulb * 0.36, bulb * 0.36);
                }

                break;
            }
        }
    }

    private static Brush Fade(Brush brush, double opacity)
    {
        brush.Opacity = opacity;
        brush.Freeze();
        return brush;
    }
}

/// <summary>Ponto de série temporal: horário em ms (unix) e valor.</summary>
public readonly record struct TimePoint(long T, double Value);

/// <summary>
/// Gráfico leve por tempo (tempo real e histórico curto dos dashboards). Eixo X proporcional ao horário, rótulos de
/// mínimo/máximo e do horário inicial/final. Intervalos sem leitura não são ligados (o traço é interrompido).
/// </summary>
public sealed class TimeSeriesChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<TimePoint>), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush), typeof(Brush), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpanMsProperty = DependencyProperty.Register(
        nameof(SpanMs), typeof(long), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(60_000L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EndMsProperty = DependencyProperty.Register(
        nameof(EndMs), typeof(long), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step), typeof(bool), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(
        nameof(Decimals), typeof(int), typeof(TimeSeriesChart), new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<TimePoint>? Points
    {
        get => (IReadOnlyList<TimePoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush LabelBrush
    {
        get => (Brush)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    /// <summary>Janela exibida (ms) terminando em <see cref="EndMs"/> (0 = último ponto).</summary>
    public long SpanMs
    {
        get => (long)GetValue(SpanMsProperty);
        set => SetValue(SpanMsProperty, value);
    }

    public long EndMs
    {
        get => (long)GetValue(EndMsProperty);
        set => SetValue(EndMsProperty, value);
    }

    /// <summary>Degrau (variáveis digitais).</summary>
    public bool Step
    {
        get => (bool)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public int Decimals
    {
        get => (int)GetValue(DecimalsProperty);
        set => SetValue(DecimalsProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var dc = drawingContext;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var points = Points ?? [];
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        const double labelHeight = 16;
        var plot = new Rect(0, 4, ActualWidth, Math.Max(0, ActualHeight - labelHeight - 6));
        if (plot.Width < 20 || plot.Height < 12)
        {
            return;
        }

        var end = EndMs > 0 ? EndMs : points.Count > 0 ? points[^1].T : 0;
        var start = end - Math.Max(1000, SpanMs);
        var visible = points.Where(p => p.T >= start && p.T <= end && double.IsFinite(p.Value)).ToList();
        var gridPen = new Pen(LabelBrush, 0.6) { DashStyle = DashStyles.Dash };
        gridPen.Freeze();
        dc.DrawLine(gridPen, plot.BottomLeft, plot.BottomRight);
        Text(dc, DateTimeOffset.FromUnixTimeMilliseconds(start).ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture), new Point(0, plot.Bottom + 3), dpi, alignRight: false);
        Text(dc, DateTimeOffset.FromUnixTimeMilliseconds(end).ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture), new Point(ActualWidth, plot.Bottom + 3), dpi, alignRight: true);
        if (visible.Count == 0)
        {
            Text(dc, "Sem leituras no período", new Point(ActualWidth / 2, plot.Top + (plot.Height / 2) - 8), dpi, alignRight: false, center: true);
            return;
        }

        var min = visible.Min(p => p.Value);
        var max = visible.Max(p => p.Value);
        if (Step)
        {
            min = Math.Min(min, 0);
            max = Math.Max(max, 1);
        }

        if (max - min < 1e-9)
        {
            min -= 1;
            max += 1;
        }

        var pad = (max - min) * 0.08;
        min -= pad;
        max += pad;
        Point P(TimePoint p) => new(plot.Left + ((p.T - start) / (double)(end - start) * plot.Width), plot.Bottom - ((p.Value - min) / (max - min) * plot.Height));

        // Interrompe o traço quando o intervalo entre pontos passa de 4× o típico.
        var gaps = visible.Zip(visible.Skip(1), (a, b) => b.T - a.T).OrderBy(g => g).ToList();
        var typical = gaps.Count > 0 ? gaps[gaps.Count / 2] : 0;
        var limit = Step ? long.MaxValue : Math.Max(typical * 4, 1);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(P(visible[0]), false, false);
            for (var i = 1; i < visible.Count; i++)
            {
                var prev = visible[i - 1];
                var cur = visible[i];
                if (cur.T - prev.T > limit)
                {
                    ctx.BeginFigure(P(cur), false, false);
                    continue;
                }

                if (Step)
                {
                    ctx.LineTo(new Point(P(cur).X, P(prev).Y), true, true);
                }

                ctx.LineTo(P(cur), true, true);
            }

            if (Step)
            {
                ctx.LineTo(new Point(plot.Right, P(visible[^1]).Y), true, true);
            }
        }

        g.Freeze();
        var pen = new Pen(Stroke, 2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.PushClip(new RectangleGeometry(plot));
        dc.DrawGeometry(null, pen, g);
        dc.Pop();
        var format = "N" + Math.Clamp(Decimals, 0, 6);
        Text(dc, (max - pad).ToString(format, CultureInfo.CurrentCulture), new Point(2, plot.Top), dpi, alignRight: false);
        Text(dc, (min + pad).ToString(format, CultureInfo.CurrentCulture), new Point(2, plot.Bottom - 16), dpi, alignRight: false);
    }

    private void Text(DrawingContext dc, string text, Point at, double dpi, bool alignRight, bool center = false)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, LabelBrush, dpi);
        var x = center ? at.X - (ft.Width / 2) : alignRight ? at.X - ft.Width : at.X;
        dc.DrawText(ft, new Point(x, at.Y));
    }
}
