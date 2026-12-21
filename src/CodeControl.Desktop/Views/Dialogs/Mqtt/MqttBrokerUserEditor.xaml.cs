using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Mqtt;

namespace CodeControl.Desktop.Views.Dialogs.Mqtt;

/// <summary>
/// O PasswordBox do WPF não permite binding da senha (de propósito, para ela não ficar em propriedades
/// observáveis); o code-behind repassa o texto ao view model só quando o usuário digita.
/// </summary>
public partial class MqttBrokerUserEditor : UserControl
{
    public MqttBrokerUserEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => (UserNameBox.IsEnabled ? (Control)UserNameBox : PasswordBox).Focus();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MqttBrokerUserEditorViewModel vm)
        {
            vm.Password = PasswordBox.Password;
        }
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MqttBrokerUserEditorViewModel vm)
        {
            vm.ConfirmPassword = ConfirmBox.Password;
        }
    }
}
