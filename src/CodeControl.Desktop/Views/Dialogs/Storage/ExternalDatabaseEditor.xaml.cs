using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Storage;

namespace CodeControl.Desktop.Views.Dialogs.Storage;

public partial class ExternalDatabaseEditor : UserControl
{
    public ExternalDatabaseEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }

    // PasswordBox não tem binding (de propósito, para a senha não ficar em propriedade observável).
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExternalDatabaseEditorViewModel vm)
        {
            vm.Password = PasswordBox.Password;
        }
    }
}
