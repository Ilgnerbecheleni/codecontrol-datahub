using System.Text.RegularExpressions;

namespace CodeControl.Core.Storage;

/// <summary>
/// Nomes de banco, schema, tabela e coluna informados pelo usuário. Só letras sem acento, números e "_",
/// começando por letra ou "_": o nome nunca precisa de escape e não abre brecha para injeção de SQL
/// (os nomes também são sempre delimitados pelo dialeto ao montar o comando).
/// </summary>
public static partial class SqlIdentifier
{
    public const int MaxLength = 63;

    public static bool IsValid(string? name) => name is { Length: > 0 and <= MaxLength } && Pattern().IsMatch(name);

    public static string Rule(string what) =>
        $"{what} deve ter até {MaxLength} caracteres: letras sem acento, números e _, começando por letra ou _.";

    /// <summary>Gera um nome válido a partir de um texto livre (ex.: "Temperatura do forno" → "Temperatura_do_forno").</summary>
    public static string Suggest(string? text, string fallback = "Coluna")
    {
        var normalized = (text ?? string.Empty).Normalize(System.Text.NormalizationForm.FormD);
        var builder = new System.Text.StringBuilder();
        foreach (var c in normalized)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                builder.Append(c);
            }
            else if ((char.IsWhiteSpace(c) || c is '-' or '.' or '/') && builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        var result = builder.ToString().Trim('_');
        if (result.Length == 0)
        {
            result = fallback;
        }

        if (char.IsAsciiDigit(result[0]))
        {
            result = "_" + result;
        }

        return result.Length > MaxLength ? result[..MaxLength] : result;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Pattern();
}
