using System.Text.RegularExpressions;
using CodeControl.DataHub.Domain.Common;

namespace CodeControl.DataHub.Domain.Connections;

/// <summary>
/// Referência a uma credencial. A senha nunca é guardada no cadastro: guardamos só o
/// nome do segredo (variável de ambiente ou chave de configuração), resolvido em tempo de execução.
/// </summary>
public sealed partial record CredentialRef
{
    private CredentialRef(string username, string passwordSecretName)
    {
        Username = username;
        PasswordSecretName = passwordSecretName;
    }

    public string Username { get; }

    public string PasswordSecretName { get; }

    public static Result<CredentialRef> Create(string username, string passwordSecretName)
    {
        var errors = new List<Error>();
        if (string.IsNullOrWhiteSpace(username))
        {
            errors.Add(Error.Validation("credentials.username", "O usuário é obrigatório."));
        }

        if (string.IsNullOrWhiteSpace(passwordSecretName) || !SecretNameRegex().IsMatch(passwordSecretName))
        {
            errors.Add(Error.Validation(
                "credentials.passwordSecretName",
                "Informe o nome do segredo (ex.: MQTT_PLANTA1_PASSWORD), não a senha."));
        }

        return errors.Count == 0
            ? new CredentialRef(username.Trim(), passwordSecretName)
            : Result<CredentialRef>.Failure(errors);
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_:.\-]{0,127}$")]
    private static partial Regex SecretNameRegex();
}
