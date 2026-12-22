using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Alarms;

namespace CodeControl.Desktop.Views.Pages;

public partial class NotificationsView : UserControl
{
    public NotificationsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is NotificationsViewModel old)
            {
                old.PasswordSaved -= OnPasswordSaved;
            }

            if (e.NewValue is NotificationsViewModel vm)
            {
                vm.PasswordSaved += OnPasswordSaved;
            }
        };
    }

    private void OnPasswordSaved(object? sender, EventArgs e) => PasswordBox.Clear();

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is NotificationsViewModel vm)
        {
            vm.Password = PasswordBox.Password;
        }
    }
}
