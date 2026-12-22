using System.Windows.Controls;
using CodeControl.Core.Users;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Users;

namespace CodeControl.Desktop.Views.Dialogs.Users;

public partial class UserGroupEditor : UserControl
{
    public UserGroupEditor() => InitializeComponent();

    private void OnTemplateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is UserGroupEditorViewModel vm && TemplateBox.SelectedItem is Option<UserRole> template)
        {
            vm.ApplyTemplateCommand.Execute(template);
        }
    }
}
