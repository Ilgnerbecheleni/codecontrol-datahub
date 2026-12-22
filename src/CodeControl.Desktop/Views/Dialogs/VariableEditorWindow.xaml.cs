using System.Windows.Controls;

namespace CodeControl.Desktop.Views.Dialogs;

public partial class VariableEditorWindow
{
    public VariableEditorWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }

    private void OnReferencePicked(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is ViewModels.VariableEditorViewModel vm && ReferencePicker.SelectedItem is string reference)
        {
            vm.InsertReferenceCommand.Execute(reference);
            ReferencePicker.SelectedItem = null;
        }
    }
}
