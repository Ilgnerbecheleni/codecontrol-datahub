namespace CodeControl.Core.Users;

public sealed class User
{
    public const int MinPasswordLength = 8;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string UserName { get; set; } = string.Empty;

    public string FullName { get; set; } = string.Empty;

    public UserRole Role { get; set; } = UserRole.Viewer;

    /// <summary>Hash no formato do <c>IPasswordHasher</c>. A senha em texto nunca é armazenada.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Grupo personalizado (permissões granulares). Nulo = permissões do perfil padrão.</summary>
    public Guid? GroupId { get; set; }

    public bool Active { get; set; } = true;

    /// <summary>Senha definida pelo administrador: o usuário troca no próximo login.</summary>
    public bool MustChangePassword { get; set; }

    public int FailedLoginCount { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }
}
