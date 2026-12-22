using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels.Dashboards;
using CodeControl.Desktop.Views.Dashboards;

namespace CodeControl.Desktop.Views.Pages;

public partial class DashboardsView : UserControl
{
    private DashboardsViewModel? _vm;

    public DashboardsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null)
            {
                _vm.FullScreenRequested -= OnFullScreen;
            }

            _vm = e.NewValue as DashboardsViewModel;
            if (_vm is not null)
            {
                _vm.FullScreenRequested += OnFullScreen;
            }
        };
        PreviewKeyDown += OnKeyDown;
    }

    private void OnFullScreen(object? sender, EventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        var window = new DashboardFullScreenWindow { DataContext = _vm, Owner = Window.GetWindow(this) };
        window.Show();
    }

    /// <summary>Atalhos do editor: Delete remove, setas movem (Shift = 10 px), Ctrl+D duplica, Ctrl+S salva.</summary>
    private async void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm is not { IsEditing: true } vm || Keyboard.FocusedElement is TextBox or ComboBox)
        {
            return;
        }

        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            await vm.SaveCommand.ExecuteAsync(null);
            return;
        }

        if (vm.SelectedWidget is not { } widget)
        {
            return;
        }

        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
        switch (e.Key)
        {
            case Key.Delete:
                vm.DeleteWidgetCommand.Execute(null);
                break;
            case Key.D when Keyboard.Modifiers == ModifierKeys.Control:
                vm.DuplicateWidgetCommand.Execute(null);
                break;
            case Key.Left:
                vm.MoveBy(widget, -step, 0, snap: false);
                break;
            case Key.Right:
                vm.MoveBy(widget, step, 0, snap: false);
                break;
            case Key.Up:
                vm.MoveBy(widget, 0, -step, snap: false);
                break;
            case Key.Down:
                vm.MoveBy(widget, 0, step, snap: false);
                break;
            default:
                return;
        }

        e.Handled = true;
    }
}
