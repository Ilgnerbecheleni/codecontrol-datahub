using CodeControl.Application.Configuration;

namespace CodeControl.Desktop.ViewModels;

/// <summary>
/// Recarrega a tela quando o cadastro muda (em qualquer aba ou diálogo). O evento pode vir de
/// qualquer thread, então a recarga é despachada para a thread da interface.
/// </summary>
internal sealed class CatalogRefresh : IDisposable
{
    private readonly IConfigurationChangeNotifier _notifier;
    private readonly Func<Task> _reload;
    private bool _pending;

    public CatalogRefresh(IConfigurationChangeNotifier notifier, Func<Task> reload)
    {
        _notifier = notifier;
        _reload = reload;
        _notifier.Changed += OnChanged;
    }

    public void Dispose() => _notifier.Changed -= OnChanged;

    private void OnChanged(object? sender, ConfigurationChangedEventArgs e)
    {
        if (_pending)
        {
            return;
        }

        _pending = true;
        System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            _pending = false;
            await _reload();
        });
    }
}
