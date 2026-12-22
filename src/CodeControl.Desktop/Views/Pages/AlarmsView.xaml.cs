using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels.Alarms;

namespace CodeControl.Desktop.Views.Pages;

public partial class AlarmsView : UserControl
{
    public AlarmsView() => InitializeComponent();

    private void OnDefinitionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is AlarmsViewModel vm && vm.SelectedDefinition is { } row && vm.EditAlarmCommand.CanExecute(row))
        {
            vm.EditAlarmCommand.Execute(row);
        }
    }
}
