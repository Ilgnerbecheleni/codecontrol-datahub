using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Core.Common;

namespace CodeControl.Desktop.ViewModels;

/// <summary>Opção de ComboBox: valor + texto em português.</summary>
public sealed record Option<T>(T Value, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// Converte os campos numéricos digitados (strings) e acumula mensagens de erro.
/// Campos de formulário são strings de propósito: assim um texto inválido vira uma mensagem clara
/// em vez de ser descartado silenciosamente pelo binding do WPF.
/// Aceita vírgula ou ponto como separador decimal.
/// </summary>
internal sealed class FormParser
{
    public List<string> Errors { get; } = [];

    public int Int(string? text, string label, int fallback = 0)
    {
        if (int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) ||
            int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return value;
        }

        Errors.Add($"{label}: informe um número inteiro.");
        return fallback;
    }

    public int? OptionalInt(string? text, string label) =>
        string.IsNullOrWhiteSpace(text) ? null : Int(text, label);

    public double Double(string? text, string label, double fallback = 0)
    {
        if (TryParseDouble(text, out var value))
        {
            return value;
        }

        Errors.Add($"{label}: informe um número válido.");
        return fallback;
    }

    public double? OptionalDouble(string? text, string label) =>
        string.IsNullOrWhiteSpace(text) ? null : Double(text, label);

    public static bool TryParseDouble(string? text, out double value)
    {
        var normalized = text?.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    public static string Format(double value) => value.ToString("0.######", CultureInfo.CurrentCulture);

    public static string Format(double? value) => value is { } v ? Format(v) : string.Empty;
}

internal static class ErrorList
{
    public static void Show(ObservableCollection<string> target, IEnumerable<string> messages)
    {
        target.Clear();
        foreach (var message in messages.Distinct())
        {
            target.Add(message);
        }
    }

    public static IEnumerable<string> Messages(Result result) => result.Errors.Select(e => e.Message);
}
