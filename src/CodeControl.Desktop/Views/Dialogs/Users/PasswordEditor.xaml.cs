using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Users;

namespace CodeControl.Desktop.Views.Dialogs.Users;

public partial class PasswordEditor : UserControl
{
    public PasswordEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext is PasswordEditorViewModel { IsOwn: true } ? CurrentBox : NewBox).Focus();
    }

    private PasswordEditorViewModel? Vm => DataContext as PasswordEditorViewModel;

    private void OnCurrentChanged(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.CurrentPassword = CurrentBox.Password;
        }
    }

    private void OnNewChanged(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.NewPassword = NewBox.Password;
        }
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.Confirmation = ConfirmBox.Password;
        }
    }
}
