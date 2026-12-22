using System.Windows.Controls;

namespace CodeControl.Desktop.Views.Dialogs.Mqtt;

public partial class MqttPublicationEditor : UserControl
{
    public MqttPublicationEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }
}
