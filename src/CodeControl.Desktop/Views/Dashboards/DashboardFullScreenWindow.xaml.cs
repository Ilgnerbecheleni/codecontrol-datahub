using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using CodeControl.Desktop.ViewModels.Dashboards;

namespace CodeControl.Desktop.Views.Dashboards;

/// <summary>Tela cheia de um dashboard (modo visualização). Esc fecha; setas trocam de dashboard; a dica some sozinha.</summary>
public partial class DashboardFullScreenWindow : Window
{
    public DashboardFullScreenWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => FadeHint();
        PreviewKeyDown += OnKeyDown;
        MouseMove += (_, _) => ShowHint();
    }

    private DashboardsViewModel? Page => DataContext as DashboardsViewModel;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape or Key.F11:
                Close();
                break;
            case Key.Right or Key.PageDown:
                Step(+1);
                break;
            case Key.Left or Key.PageUp:
                Step(-1);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void Step(int direction)
    {
        if (Page is not { Dashboards.Count: > 1 } page)
        {
            return;
        }

        var index = page.SelectedDashboard is null ? 0 : page.Dashboards.IndexOf(page.SelectedDashboard);
        page.SelectedDashboard = page.Dashboards[(index + direction + page.Dashboards.Count) % page.Dashboards.Count];
        ShowHint();
    }

    private void ShowHint()
    {
        Hint.BeginAnimation(OpacityProperty, null);
        Hint.Opacity = 1;
        FadeHint();
    }

    private void FadeHint() =>
        Hint.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.6)) { BeginTime = TimeSpan.FromSeconds(3) });
}
