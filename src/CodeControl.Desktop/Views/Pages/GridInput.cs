using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeControl.Desktop.Views.Pages;

/// <summary>Ajuda as tabelas a distinguir duplo clique numa linha (abre o editor) de clique no cabeçalho/rolagem.</summary>
internal static class GridInput
{
    public static bool IsRowDoubleClick(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return false;
        }

        for (var current = e.OriginalSource as DependencyObject; current is not null; current = Parent(current))
        {
            if (current is DataGridRow)
            {
                return true;
            }

            if (current is DataGrid or System.Windows.Controls.Primitives.DataGridColumnHeader or System.Windows.Controls.Primitives.ScrollBar)
            {
                return false;
            }
        }

        return false;
    }

    private static DependencyObject? Parent(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

    public static void Execute(ICommand command, MouseButtonEventArgs e)
    {
        if (IsRowDoubleClick(e) && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
