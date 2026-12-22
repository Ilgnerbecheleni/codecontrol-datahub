using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels.Dashboards;

namespace CodeControl.Desktop.Views.Dashboards;

/// <summary>
/// Área de desenho do dashboard. Arrastar move, a alça redimensiona (grade de 10; Alt desliga a grade). Os deltas do
/// Thumb já vêm nas coordenadas lógicas, mesmo com o Viewbox escalando a área.
/// </summary>
public partial class DashboardCanvas : UserControl
{
    public DashboardCanvas() => InitializeComponent();

    private DashboardsViewModel? Page => DataContext as DashboardsViewModel;

    private static bool Snap => (Keyboard.Modifiers & ModifierKeys.Alt) == 0;

    private void OnMoveStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WidgetViewModel widget } && Page is { } page)
        {
            page.SelectCommand.Execute(widget);
            Focus();
        }
    }

    private void OnMoveDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WidgetViewModel widget })
        {
            Page?.MoveBy(widget, e.HorizontalChange, e.VerticalChange, Snap);
        }
    }

    private void OnResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WidgetViewModel widget })
        {
            Page?.ResizeBy(widget, e.HorizontalChange, e.VerticalChange, Snap);
        }
    }

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Os Thumbs dos componentes marcam o clique como tratado; aqui só chega clique na área vazia.
        if (Page is { IsEditing: true } page)
        {
            page.SelectCommand.Execute(null);
        }
    }
}
