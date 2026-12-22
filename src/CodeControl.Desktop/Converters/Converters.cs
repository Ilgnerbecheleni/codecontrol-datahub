using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using CodeControl.Contracts;
using CodeControl.Core.Values;

namespace CodeControl.Desktop.Converters;

/// <summary>true → Visible; false/null → Collapsed. Com parâmetro "Invert" inverte.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value switch
        {
            bool b => b,
            int i => i != 0,
            string s => !string.IsNullOrWhiteSpace(s),
            null => false,
            _ => true,
        };
        if (parameter is "Invert")
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

/// <summary>Busca um brush do tema atual pela chave (ex.: "Brush.Success").</summary>
internal static class ThemeBrushes
{
    public static Brush Get(string key) =>
        System.Windows.Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}

/// <summary>Qualidade → cor (texto, ícone e fundo suave). Parâmetro "Soft" devolve a versão translúcida.</summary>
public sealed class QualityToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var soft = parameter is "Soft";
        var key = value switch
        {
            DataQuality.Good => "Success",
            DataQuality.Bad => "Danger",
            DataQuality.Disconnected => "Danger",
            DataQuality.Stale or DataQuality.Uncertain => "Warning",
            DataQuality.Waiting => "Info",
            _ => "Neutral",
        };
        if (soft && key == "Info")
        {
            key = "Accent";
        }

        return ThemeBrushes.Get(soft ? $"Brush.{key}Soft" : $"Brush.{key}");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class DeviceStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var soft = parameter is "Soft";
        var key = value switch
        {
            DeviceConnectionState.Connected => "Success",
            DeviceConnectionState.Faulted => "Danger",
            DeviceConnectionState.Reconnecting or DeviceConnectionState.Connecting => "Warning",
            DeviceConnectionState.WaitingData => soft ? "Accent" : "Info",
            _ => "Neutral",
        };
        return ThemeBrushes.Get(soft ? $"Brush.{key}Soft" : $"Brush.{key}");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class LogSeverityToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => ThemeBrushes.Get(value switch
    {
        LogSeverity.Critical or LogSeverity.Error => "Brush.Danger",
        LogSeverity.Warning => "Brush.Warning",
        LogSeverity.Information => "Brush.Info",
        _ => "Brush.TextMuted",
    });

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Traduz enums para o texto em português mostrado ao usuário.</summary>
public sealed class DisplayTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => DisplayText.For(value);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Fração 0..1 → GridLength em estrelas, para barras proporcionais sem código na View.
/// Parâmetro "Rest" devolve o complemento (1 - fração).
/// </summary>
/// <summary>Inverte um booleano nos dois sentidos (usado em pares de RadioButton).</summary>
public sealed class InvertBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

public sealed class FractionToStarConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var fraction = value is double d ? Math.Clamp(d, 0, 1) : 0;
        return new GridLength(parameter is "Rest" ? 1 - fraction : fraction, GridUnitType.Star);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// "#RRGGBB" → pincel congelado. Texto inválido ou vazio (cor sendo digitada) vira UnsetValue: o elemento usa o
/// valor do tema em vez de gerar erro de conversão.
/// </summary>
public sealed class HexBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string text && CodeControl.Core.Dashboards.Dashboard.IsColor(text))
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text));
            brush.Freeze();
            return brush;
        }

        return DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
