namespace CodeControl.Desktop.Views.Dialogs;

public partial class WriteValueWindow
{
    public WriteValueWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => ValueBox.Focus();
    }
}
