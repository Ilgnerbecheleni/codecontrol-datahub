using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CodeControl.Contracts;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels;

namespace CodeControl.Desktop.Views;

/// <summary>
/// Code-behind só com o que é da janela (chrome, posição, atalhos). Regras ficam no <see cref="ShellViewModel"/>.
/// </summary>
public partial class MainWindow
{
    private const double SidebarExpanded = 232;
    private const double SidebarCollapsed = 60;

    private readonly ShellViewModel _shell;
    private readonly LayoutStore _layout;
    private readonly IDialogService _dialogs;
    private readonly IRuntimeClient _runtime;
    private bool _closingForLogout;
    private bool _exitConfirmed;

    public MainWindow(ShellViewModel shell, LayoutStore layout, IDialogService dialogs, IRuntimeClient runtime)
    {
        InitializeComponent();
        _shell = shell;
        _layout = layout;
        _dialogs = dialogs;
        _runtime = runtime;
        DataContext = shell;

        RestorePlacement();
        ApplySidebar();
        ApplyLogPanel();
        shell.PropertyChanged += OnShellPropertyChanged;
        StateChanged += (_, _) => ApplyWindowState();
        ApplyWindowState();

        InputBindings.Add(new KeyBinding(shell.SaveWorkspaceCommand, Key.S, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(shell.ToggleSidebarCommand, Key.B, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(shell.ToggleLogPanelCommand, Key.L, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(shell.LockSessionCommand, Key.L, ModifierKeys.Control | ModifierKeys.Shift));
        InputBindings.Add(new KeyBinding(shell.StartAcquisitionCommand, Key.F5, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(shell.StopAcquisitionCommand, Key.F5, ModifierKeys.Shift));
        InputBindings.Add(new KeyBinding(shell.NewDeviceCommand, Key.N, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(shell.ToggleThemeCommand, Key.T, ModifierKeys.Control | ModifierKeys.Shift));
    }

    public event EventHandler? ExitRequested;

    public void CloseForLogout()
    {
        _closingForLogout = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        // Só no modo integrado fechar a janela para a coleta; com o serviço, a aquisição continua.
        if (!_closingForLogout && !_exitConfirmed && _runtime.HostKind == RuntimeHostKind.Embedded && _runtime.State != AcquisitionState.Stopped)
        {
            var confirmed = _dialogs.Confirm(
                "Fechar o CodeControl DataHub",
                "A aquisição está em execução no modo integrado (o serviço do Windows não foi encontrado), " +
                "então fechar o aplicativo vai parar a coleta de dados.\n\nPara a coleta continuar com a interface fechada, instale o serviço (scripts\\install-service.ps1).",
                "Parar e fechar",
                danger: true);
            if (!confirmed)
            {
                e.Cancel = true;
                return;
            }
        }

        _exitConfirmed = true;
        SavePlacement();
        _shell.Stop();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!_closingForLogout)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.IsSidebarCollapsed))
        {
            ApplySidebar();
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsLogPanelVisible))
        {
            ApplyLogPanel();
        }
    }

    private void ApplySidebar() => SidebarColumn.Width = new GridLength(_shell.IsSidebarCollapsed ? SidebarCollapsed : SidebarExpanded);

    private void ApplyLogPanel()
    {
        var visible = _shell.IsLogPanelVisible;
        LogRow.Height = visible ? new GridLength(_shell.LogPanelHeight) : new GridLength(0);
        SplitterRow.Height = visible ? new GridLength(5) : new GridLength(0);
        LogPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        LogSplitter.Visibility = LogPanel.Visibility;
    }

    private void OnLogSplitterDragCompleted(object sender, DragCompletedEventArgs e) =>
        _shell.LogPanelHeight = LogRow.ActualHeight;

    private void ApplyWindowState()
    {
        // Com WindowChrome, a janela maximizada ultrapassa a tela em alguns pixels: compensamos com a borda.
        RootBorder.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(1);
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restaurar" : "Maximizar";
    }

    private void RestorePlacement()
    {
        var s = _layout.Current;
        Width = Math.Max(MinWidth, s.Width);
        Height = Math.Max(MinHeight, s.Height);
        if (s.Left is { } left && s.Top is { } top &&
            left >= SystemParameters.VirtualScreenLeft && top >= SystemParameters.VirtualScreenTop &&
            left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        if (s.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SavePlacement()
    {
        var s = _layout.Current;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
        {
            s.Left = bounds.Left;
            s.Top = bounds.Top;
            s.Width = bounds.Width;
            s.Height = bounds.Height;
        }

        s.Maximized = WindowState == WindowState.Maximized;
        _shell.CaptureLayout();
        try
        {
            _layout.Save();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Já registrado pelo LayoutStore; não impede o fechamento.
        }
    }

    private void OnTabSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs))
        {
            return; // eventos de seleção de listas internas sobem até aqui
        }

        // A faixa de abas não mostra barra de rolagem: garantimos que a aba ativa fique visível.
        Dispatcher.BeginInvoke(() =>
        {
            if (Tabs.ItemContainerGenerator.ContainerFromItem(Tabs.SelectedItem) is FrameworkElement tab)
            {
                tab.BringIntoView();
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();
}
