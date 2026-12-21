using System.Windows;
using CodeControl.Desktop.ViewModels;

namespace CodeControl.Desktop.Views;

public partial class LoginWindow
{
    private readonly LoginViewModel _vm;

    public LoginWindow(LoginViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.Authenticated += (_, _) => DialogResult = true;
        vm.CloseRequested += (_, _) => DialogResult = false;
        Loaded += (_, _) =>
        {
            if (string.IsNullOrEmpty(vm.UserName))
            {
                UserNameBox.Focus();
            }
            else
            {
                PasswordBox.Focus();
            }
        };
    }

    // O PasswordBox não expõe a senha por binding (por segurança); repassamos ao ViewModel aqui.
    private void OnPasswordChanged(object sender, RoutedEventArgs e) => _vm.Password = PasswordBox.Password;

    private void OnConfirmationChanged(object sender, RoutedEventArgs e) => _vm.PasswordConfirmation = ConfirmationBox.Password;
}
