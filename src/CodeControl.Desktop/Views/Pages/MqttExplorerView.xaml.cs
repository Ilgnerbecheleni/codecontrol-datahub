using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Mqtt;

namespace CodeControl.Desktop.Views.Pages;

public partial class MqttExplorerView : UserControl
{
    public MqttExplorerView() => InitializeComponent();

    /// <summary>O SelectedItem do TreeView é somente leitura no WPF; a seleção chega ao view model por aqui.</summary>
    private void OnTreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is MqttExplorerViewModel vm)
        {
            vm.SelectedNode = e.NewValue as TopicNode;
        }
    }
}
