using System.Windows;
using System.Windows.Controls;
using CodeControl.Desktop.ViewModels.Dashboards;

namespace CodeControl.Desktop.Views.Dashboards;

/// <summary>Escolhe o template "Widget.&lt;Tipo&gt;" do dicionário DashboardWidgets.xaml.</summary>
public sealed class WidgetTemplateSelector : DataTemplateSelector
{
    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is WidgetViewModel widget && container is FrameworkElement element
            ? element.TryFindResource($"Widget.{widget.Kind}") as DataTemplate
            : base.SelectTemplate(item, container);
}
