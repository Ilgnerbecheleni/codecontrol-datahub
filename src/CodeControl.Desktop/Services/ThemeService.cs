using System.Windows;

namespace CodeControl.Desktop.Services;

public enum AppTheme
{
    Dark,
    Light,
}

/// <summary>Troca o dicionário de cores em tempo de execução (os estilos usam DynamicResource).</summary>
public sealed class ThemeService
{
    public AppTheme Current { get; private set; } = AppTheme.Dark;

    public event EventHandler? ThemeChanged;

    public void Apply(AppTheme theme)
    {
        var dictionaries = System.Windows.Application.Current.Resources.MergedDictionaries;
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/CodeControl.DataHub;component/Themes/{theme}.xaml", UriKind.Absolute),
        };

        // O dicionário de cores é sempre o primeiro (ver App.xaml).
        dictionaries[0] = palette;
        Current = theme;
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }
}
