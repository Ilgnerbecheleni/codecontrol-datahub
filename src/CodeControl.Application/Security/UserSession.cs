using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Security;

/// <summary>Usuário autenticado, sem dados sensíveis (nada de hash de senha aqui).</summary>
public sealed record AuthenticatedUser(Guid Id, string UserName, string FullName, UserRole Role)
{
    public bool Has(Permission permission) => RolePermissions.Has(Role, permission);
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
            : Error.Forbidden($"O perfil {_current.Role.DisplayName()} não tem permissão para esta operação.");
    }
}
