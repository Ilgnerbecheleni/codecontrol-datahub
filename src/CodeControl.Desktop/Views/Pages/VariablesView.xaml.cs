using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels;

namespace CodeControl.Desktop.Views.Pages;

public partial class VariablesView : UserControl
{
    public VariablesView() => InitializeComponent();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is VariablesViewModel vm)
        {
            GridInput.Execute(vm.EditCommand, e);
        }
    }
}
