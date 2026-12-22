using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.Controls;
using CodeControl.Desktop.ViewModels.History;
using ScottPlot;
using ScottPlot.Plottables;

namespace CodeControl.Desktop.Views.Pages;

/// <summary>
/// O ScottPlot é um controle com estado próprio (eixos, zoom), por isso o desenho fica aqui e não num binding.
/// A view só traduz eventos: dados novos → desenhar; mouse → cursor; exportação → imagem do gráfico como está.
/// </summary>
public partial class HistoryView : UserControl
{
    private HistoryViewModel? _vm;
    private Crosshair? _cross;

    public HistoryView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as HistoryViewModel);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Redraw(keepX: true); // o tema pode ter mudado enquanto a aba estava escondida
            }
        };
        Chart.MouseMove += OnChartMouseMove;
        Chart.MouseLeave += (_, _) => HideCursor();
        RawTable.AutoGeneratingColumn += (_, e) =>
        {
            if (_vm?.Table?.Table is { } table && table.Columns.Contains(e.PropertyName))
            {
                e.Column.Header = table.Columns[e.PropertyName]!.Caption;
            }
        };
        ConfigureMenu();
    }

    private void Attach(HistoryViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.ChartInvalidated -= OnChartInvalidated;
            _vm.ZoomResetRequested -= OnZoomReset;
            _vm.RenderChartImage = null;
        }

        _vm = vm;
        if (vm is not null)
        {
            vm.ChartInvalidated += OnChartInvalidated;
            vm.ZoomResetRequested += OnZoomReset;
            vm.RenderChartImage = RenderImage;
            Redraw(keepX: false);
        }
    }

    private void OnChartInvalidated(object? sender, EventArgs e) => Redraw(keepX: true);

    private void OnZoomReset(object? sender, EventArgs e) => Redraw(keepX: false);

    private void Redraw(bool keepX)
    {
        if (_vm is null)
        {
            return;
        }

        AxisLimits? previous = keepX && Chart.Plot.GetPlottables().Any() ? Chart.Plot.Axes.GetLimits() : null;
        ((IPlotControl)Chart).Reset();
        ConfigureMenu();
        var theme = ChartTheme.FromResources(System.Windows.Application.Current.Resources);
        _cross = HistoryChartRenderer.Render(Chart.Plot, _vm.SeriesItems.ToList(), _vm.SelectedChartKind.Value, _vm.SeparateAxes, _vm.ShowMinMax, theme);
        if (previous is { } limits)
        {
            Chart.Plot.Axes.SetLimitsX(limits.Left, limits.Right);
        }

        Chart.Refresh();
    }

    private void ConfigureMenu()
    {
        Chart.Menu?.Clear();
        Chart.Menu?.Add("Ajustar zoom", _ => OnZoomReset(this, EventArgs.Empty));
        Chart.Menu?.Add("Salvar imagem (PNG)…", _ => _vm?.ExportPngCommand.Execute(null));
        Chart.Menu?.Add("Salvar relatório (PDF)…", _ => _vm?.ExportPdfCommand.Execute(null));
    }

    private void OnChartMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm is not { HasResult: true } || _cross is null)
        {
            return;
        }

        var pixel = Chart.GetPlotPixelPosition(e);
        var c = Chart.Plot.GetCoordinates(pixel);
        if (!c.AreReal)
        {
            return;
        }

        _cross.IsVisible = true;
        _cross.X = c.X;
        _vm.UpdateCursor(c.X);
        Chart.Refresh();
    }

    private void HideCursor()
    {
        if (_cross is { IsVisible: true })
        {
            _cross.IsVisible = false;
            Chart.Refresh();
        }

        _vm?.UpdateCursor(double.NaN);
    }

    private byte[] RenderImage(int width, int height, bool jpeg)
    {
        var crossVisible = _cross?.IsVisible ?? false;
        if (_cross is not null)
        {
            _cross.IsVisible = false;
        }

        Chart.Plot.Legend.IsVisible = true;
        Chart.Plot.Legend.Alignment = Alignment.UpperLeft;
        try
        {
            return Chart.Plot.GetImageBytes(width, height, jpeg ? ImageFormat.Jpeg : ImageFormat.Png);
        }
        finally
        {
            Chart.Plot.Legend.IsVisible = false;
            if (_cross is not null)
            {
                _cross.IsVisible = crossVisible;
            }

            Chart.Refresh();
        }
    }
}
