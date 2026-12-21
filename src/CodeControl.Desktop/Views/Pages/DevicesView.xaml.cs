using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CodeControl.Desktop.ViewModels;

namespace CodeControl.Desktop.Views.Pages;

/// <summary>
/// Code-behind mínimo: só repassa eventos que o WPF não expõe como binding
/// (seleção do TreeView e duplo clique na linha). Toda regra continua no ViewModel.
/// </summary>
public partial class DevicesView : UserControl
{
    public DevicesView() => InitializeComponent();

    private DevicesViewModel? ViewModel => DataContext as DevicesViewModel;

    private void OnTreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        ViewModel?.Select(e.NewValue as TreeNode);

    private void OnVariableDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            GridInput.Execute(vm.EditVariableCommand, e);
        }
    }
}
