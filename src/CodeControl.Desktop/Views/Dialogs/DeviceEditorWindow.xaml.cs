namespace CodeControl.Desktop.Views.Dialogs;

public partial class DeviceEditorWindow
{
    public DeviceEditorWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }
}
