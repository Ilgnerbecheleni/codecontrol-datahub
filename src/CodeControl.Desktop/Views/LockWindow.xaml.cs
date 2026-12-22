using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels.Users;

namespace CodeControl.Desktop.Views;

/// <summary>Janela modal de bloqueio. Só fecha ao desbloquear ou trocar de usuário (Alt+F4 é ignorado).</summary>
public partial class LockWindow : Window
{
    private bool _allowClose;

    public LockWindow(LockViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Unlocked += (_, _) => Finish(true);
        vm.SwitchUserRequested += (_, _) => Finish(false);
        Loaded += (_, _) => PasswordBox.Focus();
    }

    /// <summary>Só para o teste de fumaça, que abre a janela sem modal para capturá-la.</summary>
    internal void AllowClose() => _allowClose = true;

    private void Finish(bool unlocked)
    {
        _allowClose = true;
        DialogResult = unlocked;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !_allowClose;
        base.OnClosing(e);
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => ((LockViewModel)DataContext).Password = PasswordBox.Password;

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ((LockViewModel)DataContext).UnlockCommand.CanExecute(null))
        {
            ((LockViewModel)DataContext).UnlockCommand.Execute(null);
        }
    }
}
