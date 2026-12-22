using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Mqtt;

namespace CodeControl.Desktop.Views.Dialogs.Mqtt;

public partial class MqttConnectionEditor : UserControl
{
    public MqttConnectionEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MqttConnectionEditorViewModel vm)
        {
            vm.Password = PasswordBox.Password;
        }
    }

    private void OnCertPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MqttConnectionEditorViewModel vm)
        {
            vm.ClientCertificatePassword = CertPasswordBox.Password;
        }
    }
}
