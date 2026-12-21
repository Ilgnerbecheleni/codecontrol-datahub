using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CodeControl.Desktop.Controls;

/// <summary>
/// Gráfico de tendência leve (linha + área), desenhado direto em OnRender. Usado nos indicadores
/// do painel, onde um componente de gráficos completo seria dependência desnecessária. Os gráficos
/// históricos (zoom, pan, cursores) chegam na etapa 6 com ScottPlot ou LiveCharts2.
/// </summary>
public sealed class TrendChart : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(TrendChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(TrendChart),
        new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(TrendChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush), typeof(Brush), typeof(TrendChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CapacityProperty = DependencyProperty.Register(
        nameof(Capacity), typeof(int), typeof(TrendChart),
        new FrameworkPropertyMetadata(120, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(TrendChart),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public Brush LabelBrush
    {
        get => (Brush)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public int Capacity
    {
        get => (int)GetValue(CapacityProperty);
        set => SetValue(CapacityProperty, value);
    }

    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        const double labelWidth = 44;
        var width = ActualWidth - labelWidth;
        var height = ActualHeight - 4;
        if (width <= 10 || height <= 10)
        {
            return;
        }

        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var values = Values ?? [];
        var max = values.Count == 0 ? 1 : Math.Max(1, values.Max());
        max = NiceCeiling(max);

        var gridPen = new Pen(GridBrush, 1) { DashStyle = DashStyles.Dash };
        gridPen.Freeze();
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var i = 0; i <= 4; i++)
        {
            var y = 2 + (height * i / 4);
            drawingContext.DrawLine(gridPen, new Point(labelWidth, y), new Point(ActualWidth, y));
            var label = new FormattedText(
                (max * (4 - i) / 4).ToString(max >= 1000 ? "N0" : "0.##", CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, LabelBrush, dpi);
            drawingContext.DrawText(label, new Point(labelWidth - label.Width - 6, y - (label.Height / 2)));
        }

        if (values.Count < 2)
        {
            return;
        }

        var capacity = Math.Max(Capacity, values.Count);
        var step = width / (capacity - 1);
        var offset = capacity - values.Count;
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var lc = line.Open())
        using (var ac = area.Open())
        {
            Point P(int i) => new(labelWidth + ((i + offset) * step), 2 + height - (values[i] / max * height));
            lc.BeginFigure(P(0), false, false);
            ac.BeginFigure(new Point(P(0).X, 2 + height), true, true);
            ac.LineTo(P(0), false, false);
            for (var i = 1; i < values.Count; i++)
            {
                lc.LineTo(P(i), true, true);
                ac.LineTo(P(i), false, false);
            }

            ac.LineTo(new Point(P(values.Count - 1).X, 2 + height), false, false);
        }

        line.Freeze();
        area.Freeze();
        var fill = Stroke.CloneCurrentValue();
        fill.Opacity = 0.15;
        fill.Freeze();
        var pen = new Pen(Stroke, 2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        drawingContext.DrawGeometry(fill, null, area);
        drawingContext.DrawGeometry(null, pen, line);
    }

    private static double NiceCeiling(double value)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var factor in new[] { 1, 2, 2.5, 5, 10 })
        {
            if (factor * magnitude >= value)
            {
                return factor * magnitude;
            }
        }

        return 10 * magnitude;
    }
}
