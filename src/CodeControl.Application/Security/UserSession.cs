using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Security;

/// <summary>Usuário autenticado, sem dados sensíveis (nada de hash de senha aqui).</summary>
/// <param name="ProfileName">Nome do perfil padrão ou do grupo personalizado, para exibição.</param>
/// <param name="Permissions">Permissões efetivas calculadas no login (grupo, se houver; senão perfil).</param>
public sealed record AuthenticatedUser(Guid Id, string UserName, string FullName, UserRole Role, string ProfileName, IReadOnlySet<Permission> Permissions, bool MustChangePassword = false)
{
    public AuthenticatedUser(Guid id, string userName, string fullName, UserRole role)
        : this(id, userName, fullName, role, role.DisplayName(), RolePermissions.Of(role))
    {
    }

    public bool Has(Permission permission) => Permissions.Contains(permission);
}

/// <summary>Sessão do usuário atual. Os serviços consultam aqui antes de qualquer alteração.</summary>
public interface IUserSession
{
    AuthenticatedUser? Current { get; }

    bool IsAuthenticated { get; }

    event EventHandler? Changed;

    void SignIn(AuthenticatedUser user);

    void SignOut();

    /// <summary>Sucesso se houver usuário com a permissão; caso contrário, erro de autorização.</summary>
    Result Require(Permission permission);
}

public static class UserSessionExtensions
{
    /// <summary>Verdadeiro se houver usuário logado com a permissão (para habilitar botões).</summary>
    public static bool Can(this IUserSession session, Permission permission) =>
        session?.Current is { } user && user.Has(permission);
}

public sealed class UserSession : IUserSession
{
    private AuthenticatedUser? _current;

    public event EventHandler? Changed;

    public AuthenticatedUser? Current => _current;

    public bool IsAuthenticated => _current is not null;

    public void SignIn(AuthenticatedUser user)
    {
        _current = user;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SignOut()
    {
        _current = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Result Require(Permission permission)
    {
        if (_current is null)
        {
            return Error.Unauthorized("Sessão expirada. Faça login novamente.");
        }

        return _current.Has(permission)
            ? Result.Success()
            : Error.Forbidden($"O perfil {_current.ProfileName} não tem a permissão \"{permission.DisplayName()}\".");
    }
}
