using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Storage;

namespace CodeControl.Desktop.Views.Dialogs.Storage;

public partial class TableBrowserView : UserControl
{
    public TableBrowserView() => InitializeComponent();

    // Mostra o nome real da coluna (a DataColumn pode ter trocado '.' e '/' para o binding funcionar).
    private void OnAutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (DataContext is TableBrowserViewModel { Rows.Table: { } table } && table.Columns[e.PropertyName] is { } column)
        {
            e.Column.Header = column.Caption;
        }
    }
}
