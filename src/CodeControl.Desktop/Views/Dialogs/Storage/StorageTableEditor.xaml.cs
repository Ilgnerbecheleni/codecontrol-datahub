using System.Windows.Controls;

namespace CodeControl.Desktop.Views.Dialogs.Storage;

public partial class StorageTableEditor : UserControl
{
    public StorageTableEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }
}
