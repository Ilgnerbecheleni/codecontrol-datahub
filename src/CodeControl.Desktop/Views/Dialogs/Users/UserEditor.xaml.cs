using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Users;

namespace CodeControl.Desktop.Views.Dialogs.Users;

/// <summary>PasswordBox não tem binding (de propósito); o code-behind repassa a senha ao view model.</summary>
public partial class UserEditor : UserControl
{
    public UserEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => UserNameBox.Focus();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is UserEditorViewModel vm)
        {
            vm.Password = PasswordBox.Password;
        }
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is UserEditorViewModel vm)
        {
            vm.PasswordConfirmation = ConfirmBox.Password;
        }
    }
}
