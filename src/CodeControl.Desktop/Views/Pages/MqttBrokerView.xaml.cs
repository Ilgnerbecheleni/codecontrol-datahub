using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Mqtt;

namespace CodeControl.Desktop.Views.Pages;

public partial class MqttBrokerView : UserControl
{
    public MqttBrokerView() => InitializeComponent();

    private void OnTlsPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MqttBrokerViewModel vm)
        {
            vm.TlsCertificatePassword = TlsPasswordBox.Password;
        }
    }
}
