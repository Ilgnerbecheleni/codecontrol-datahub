using System.Globalization;
using System.Text;
using CodeControl.Core.Common;
using CodeControl.Core.Variables;

namespace CodeControl.Core.Rockwell;

/// <summary>
/// Endereço de uma tag Logix, como aparece no Studio 5000 / CCW:
/// <c>Velocidade</c>, <c>Contagem[3]</c>, <c>Matriz[1,2]</c>, <c>Motor.Corrente</c>,
/// <c>Program:Principal.Nivel</c> e bit de inteiro <c>Status.5</c>.
/// O bit é extraído pelo DataHub do inteiro lido inteiro (escrita em bit não é suportada).
/// </summary>
public sealed record RockwellTagAddress(string TagName, int? Bit)
{
    public const int MaxLength = 200;

    public override string ToString() => Bit is null ? TagName : $"{TagName}.{Bit}";

    public static bool TryParse(string? text, out RockwellTagAddress address, out string error)
    {
        address = new RockwellTagAddress(string.Empty, null);
        var value = text?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            error = "Informe o nome da tag (ex.: Velocidade, Contagem[3], Program:Principal.Nivel).";
            return false;
        }

        if (value.Length > MaxLength)
        {
            error = $"O nome da tag deve ter no máximo {MaxLength} caracteres.";
            return false;
        }

        var name = new StringBuilder(value.Length);
        var position = 0;
        if (value.StartsWith("Program:", StringComparison.OrdinalIgnoreCase))
        {
            position = "Program:".Length;
            if (!ReadIdentifier(value, ref position, out var program))
            {
                error = "Depois de Program: informe o nome do programa (ex.: Program:Principal.Nivel).";
                return false;
            }

            if (position >= value.Length || value[position] != '.')
            {
                error = "Tag de programa precisa do nome da tag depois do ponto (ex.: Program:Principal.Nivel).";
                return false;
            }

            name.Append("Program:").Append(program).Append('.');
            position++;
        }

        int? bit = null;
        while (true)
        {
            if (!ReadIdentifier(value, ref position, out var segment))
            {
                error = $"Nome inválido perto da posição {position + 1}: use letras, números e _ (começando por letra ou _).";
                return false;
            }

            name.Append(segment);
            if (position < value.Length && value[position] == '[')
            {
                var close = value.IndexOf(']', position);
                if (close < 0)
                {
                    error = "Falta fechar o colchete do índice.";
                    return false;
                }

                var indexes = value[(position + 1)..close].Split(',');
                if (indexes.Length > 3 || indexes.Any(i => !int.TryParse(i.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                {
                    error = "Índice de matriz inválido: use até 3 números inteiros (ex.: Dados[2] ou Matriz[1,2]).";
                    return false;
                }

                name.Append('[').Append(string.Join(',', indexes.Select(i => int.Parse(i.Trim(), CultureInfo.InvariantCulture)))).Append(']');
                position = close + 1;
            }

            if (position == value.Length)
            {
                break;
            }

            if (value[position] != '.')
            {
                error = $"Caractere inesperado '{value[position]}' na posição {position + 1}.";
                return false;
            }

            position++;
            if (position < value.Length && char.IsAsciiDigit(value[position]))
            {
                var digits = value[position..];
                if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var b) || b > 63)
                {
                    error = "O bit deve ser o último item do endereço, de 0 a 63 (ex.: Status.5).";
                    return false;
                }

                bit = b;
                break;
            }

            name.Append('.');
        }

        address = new RockwellTagAddress(name.ToString(), bit);
        error = string.Empty;
        return true;
    }

    /// <summary>Tipos que o driver lê. Bit de inteiro só como booleano.</summary>
    public IEnumerable<Error> ValidateFor(DataType type)
    {
        if (type == DataType.DateTime)
        {
            yield return Error.Validation(nameof(Variable.DataType), "Tags Logix não têm tipo data/hora nativo; leia o inteiro (ex.: LINT) e converta.");
        }

        if (Bit is not null && type != DataType.Boolean)
        {
            yield return Error.Validation(nameof(Variable.DataType), "Um bit de inteiro (ex.: Status.5) deve ser do tipo booleano.");
        }
    }

    /// <summary>Tipo Logix correspondente, para orientar o cadastro.</summary>
    public static string LogixType(DataType type) => type switch
    {
        DataType.Boolean => "BOOL",
        DataType.Byte => "USINT/SINT",
        DataType.Int16 => "INT",
        DataType.UInt16 => "UINT",
        DataType.Int32 => "DINT",
        DataType.UInt32 => "UDINT",
        DataType.Int64 => "LINT",
        DataType.UInt64 => "ULINT",
        DataType.Float32 => "REAL",
        DataType.Float64 => "LREAL",
        DataType.String => "STRING",
        _ => "—",
    };

    private static bool ReadIdentifier(string value, ref int position, out string identifier)
    {
        var start = position;
        if (position >= value.Length || !(char.IsAsciiLetter(value[position]) || value[position] == '_'))
        {
            identifier = string.Empty;
            return false;
        }

        while (position < value.Length && (char.IsAsciiLetterOrDigit(value[position]) || value[position] == '_'))
        {
            position++;
        }

        identifier = value[start..position];
        return identifier.Length <= 40;
    }
}
