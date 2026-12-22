using CodeControl.Core.Common;

namespace CodeControl.Core.Users;

/// <summary>
/// Grupo de usuários com permissões escolhidas uma a uma. Um usuário em um grupo usa as permissões do grupo
/// no lugar das do perfil padrão (Administrador, Engenheiro, Operador, Visualizador).
/// </summary>
public sealed class UserGroup
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public List<Permission> Permissions { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public IReadOnlyList<Error> Validate()
    {
        var errors = new List<Error>();
        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add(Error.Validation(nameof(Name), "Informe o nome do grupo."));
        }
        else if (Name.Trim().Length > 60)
        {
            errors.Add(Error.Validation(nameof(Name), "O nome do grupo deve ter no máximo 60 caracteres."));
        }

        if (Permissions.Count == 0)
        {
            errors.Add(Error.Validation(nameof(Permissions), "Escolha ao menos uma permissão."));
        }
        else if (!Permissions.Contains(Permission.ViewData))
        {
            errors.Add(Error.Validation(nameof(Permissions), "Todo grupo precisa da permissão \"Ver dados\": sem ela a interface fica vazia."));
        }

        return errors;
    }
}
