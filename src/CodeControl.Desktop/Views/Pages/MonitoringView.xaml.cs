using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels;

namespace CodeControl.Desktop.Views.Pages;

public partial class MonitoringView : UserControl
{
    public MonitoringView() => InitializeComponent();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MonitoringViewModel vm)
        {
            GridInput.Execute(vm.EditCommand, e);
        }
    }
}
