namespace CodeControl.Desktop.Views.Dialogs;

public partial class VariableEditorWindow
{
    public VariableEditorWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }
}
