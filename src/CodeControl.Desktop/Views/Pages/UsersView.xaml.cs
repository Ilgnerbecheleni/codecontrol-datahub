using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels.Users;

namespace CodeControl.Desktop.Views.Pages;

public partial class UsersView : UserControl
{
    public UsersView() => InitializeComponent();

    private void OnUserDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is UsersViewModel vm && vm.SelectedUser is { } row && vm.CanManage)
        {
            vm.EditUserCommand.Execute(row);
        }
    }
}
