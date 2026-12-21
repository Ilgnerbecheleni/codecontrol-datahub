using System.Text.RegularExpressions;
using CodeControl.Core.Common;

namespace CodeControl.Core.Users;

public static partial class UserValidator
{
    public static IEnumerable<Error> ValidateUserName(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            yield return Error.Validation("UserName", "Informe o nome de usuário.");
        }
        else if (!UserNameRegex().IsMatch(userName.Trim()))
        {
            yield return Error.Validation("UserName", "O usuário deve ter de 3 a 50 caracteres: letras, números, ponto, hífen ou sublinhado.");
        }
    }

    /// <summary>Política mínima: 8 caracteres com letras e números.</summary>
    public static IEnumerable<Error> ValidatePassword(string? password, string? confirmation)
    {
        if (string.IsNullOrEmpty(password) || password.Length < User.MinPasswordLength)
        {
            yield return Error.Validation("Password", $"A senha deve ter pelo menos {User.MinPasswordLength} caracteres.");
        }
        else if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
        {
            yield return Error.Validation("Password", "A senha deve conter letras e números.");
        }

        if (password != confirmation)
        {
            yield return Error.Validation("PasswordConfirmation", "A confirmação não confere com a senha.");
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{3,50}$")]
    private static partial Regex UserNameRegex();
}
