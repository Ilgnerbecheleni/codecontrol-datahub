using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels.Reports;

namespace CodeControl.Desktop.Views.Pages;

public partial class ReportsView : UserControl
{
    public ReportsView() => InitializeComponent();

    private void OnReportDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ReportsViewModel vm && vm.SelectedReport is { } row && vm.CanManage)
        {
            vm.EditReportCommand.Execute(row);
        }
    }

    private void OnRunDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ReportsViewModel vm && vm.SelectedRun is { CanOpen: true } row)
        {
            vm.OpenFileCommand.Execute(row);
        }
    }
}
