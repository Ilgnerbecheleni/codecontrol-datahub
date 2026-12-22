using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Security;

/// <summary>Dados do formulário de usuário. A senha vai à parte e só é usada para gerar o hash.</summary>
public sealed record UserForm(Guid? Id, string UserName, string FullName, UserRole Role, Guid? GroupId, bool Active);

/// <summary>Usuário para listagem: sem hash de senha.</summary>
public sealed record UserSummary(
    Guid Id,
    string UserName,
    string FullName,
    UserRole Role,
    Guid? GroupId,
    string ProfileName,
    bool Active,
    bool Locked,
    bool MustChangePassword,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    IReadOnlySet<Permission> Permissions);

/// <summary>
/// Cadastro de usuários e grupos (seção 24). Toda alteração exige "Gerenciar usuários", é auditada sem senha
/// e não pode deixar o sistema sem um administrador ativo.
/// </summary>
public sealed class UserManagementService(
    IUserRepository users,
    IUserGroupRepository groups,
    IPasswordHasher hasher,
    IAuditRepository audit,
    IAccessLogRepository accessLog,
    IUserSession session,
    TimeProvider clock)
{
    public bool CanManage => session.Can(Permission.ManageUsers);

    public bool CanViewAudit => session.Can(Permission.ViewAudit);

    public async Task<IReadOnlyList<UserSummary>> ListUsersAsync(CancellationToken ct = default)
    {
        var all = await users.ListAsync(ct);
        var byId = (await groups.ListAsync(ct)).ToDictionary(g => g.Id);
        var now = clock.GetUtcNow();
        return all.Select(u =>
        {
            var group = u.GroupId is { } id && byId.TryGetValue(id, out var g) ? g : null;
            return new UserSummary(u.Id, u.UserName, u.FullName, u.Role, group?.Id, group?.Name ?? u.Role.DisplayName(), u.Active,
                u.LockedUntil is { } until && until > now, u.MustChangePassword, u.CreatedAt, u.LastLoginAt, RolePermissions.Effective(u, group));
        }).ToList();
    }

    public Task<IReadOnlyList<UserGroup>> ListGroupsAsync(CancellationToken ct = default) => groups.ListAsync(ct);

    public async Task<Result<IReadOnlyList<AuditEntry>>> ListAuditAsync(int limit, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ViewAudit);
        return auth.IsFailure ? Result<IReadOnlyList<AuditEntry>>.Failure(auth.Errors) : Result<IReadOnlyList<AuditEntry>>.Success(await audit.ListRecentAsync(limit, ct));
    }

    public async Task<Result<IReadOnlyList<AccessLogEntry>>> ListAccessAsync(int limit, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ViewAudit);
        return auth.IsFailure ? Result<IReadOnlyList<AccessLogEntry>>.Failure(auth.Errors) : Result<IReadOnlyList<AccessLogEntry>>.Success(await accessLog.ListRecentAsync(limit, ct));
    }

    /// <summary>Cria (Id nulo, senha obrigatória) ou altera um usuário. Na alteração a senha não muda aqui.</summary>
    public async Task<Result<UserSummary>> SaveUserAsync(UserForm form, string? password, string? confirmation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        var auth = session.Require(Permission.ManageUsers);
        if (auth.IsFailure)
        {
            return Result<UserSummary>.Failure(auth.Errors);
        }

        var errors = UserValidator.ValidateUserName(form.UserName).ToList();
        if (string.IsNullOrWhiteSpace(form.FullName))
        {
            errors.Add(Error.Validation("FullName", "Informe o nome completo."));
        }

        var existing = form.Id is { } id ? await users.GetAsync(id, ct) : null;
        if (form.Id is not null && existing is null)
        {
            return Error.NotFound("Usuário", "O usuário não existe mais.");
        }

        if (existing is null)
        {
            errors.AddRange(UserValidator.ValidatePassword(password, confirmation));
        }

        if (errors.Count == 0 && await users.UserNameExistsAsync(form.UserName.Trim(), form.Id, ct))
        {
            errors.Add(Error.Validation("UserName", $"Já existe o usuário \"{form.UserName.Trim()}\"."));
        }

        UserGroup? group = null;
        if (form.GroupId is { } groupId && (group = await groups.GetAsync(groupId, ct)) is null)
        {
            errors.Add(Error.Validation("GroupId", "O grupo escolhido não existe mais."));
        }

        if (existing is not null && existing.Id == session.Current?.Id && !form.Active)
        {
            errors.Add(Error.Validation("Active", "Você não pode desativar o próprio usuário."));
        }

        if (errors.Count > 0)
        {
            return Result<UserSummary>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        var user = existing ?? new User { CreatedAt = now, PasswordHash = hasher.Hash(password!), MustChangePassword = true };
        var before = existing is null ? null : Describe(existing, await GroupOfAsync(existing, ct));
        user.UserName = form.UserName.Trim();
        user.FullName = form.FullName.Trim();
        user.Role = form.Role;
        user.GroupId = group?.Id;
        user.Active = form.Active;

        var guard = await EnsureAdministratorRemainsAsync(user, group, ct);
        if (guard.IsFailure)
        {
            return Result<UserSummary>.Failure(guard.Errors);
        }

        if (existing is null)
        {
            await users.AddAsync(user, ct);
        }
        else
        {
            await users.UpdateAsync(user, ct);
        }

        var after = Describe(user, group);
        await AuditAsync(existing is null ? "Criar usuário" : "Alterar usuário", user.Id, existing is null ? after + " · troca de senha no primeiro login" : $"{before} → {after}", ct);
        return (await ListUsersAsync(ct)).First(u => u.Id == user.Id);
    }

    /// <summary>Senha nova definida pelo administrador; o usuário troca no próximo login. Também desbloqueia.</summary>
    public async Task<Result> ResetPasswordAsync(Guid userId, string password, string confirmation, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageUsers);
        if (auth.IsFailure)
        {
            return auth;
        }

        if (await users.GetAsync(userId, ct) is not { } user)
        {
            return Error.NotFound("Usuário", "O usuário não existe mais.");
        }

        var errors = UserValidator.ValidatePassword(password, confirmation).ToList();
        if (errors.Count > 0)
        {
            return Result.Failure(errors);
        }

        user.PasswordHash = hasher.Hash(password);
        user.MustChangePassword = user.Id != session.Current?.Id;
        user.FailedLoginCount = 0;
        user.LockedUntil = null;
        await users.UpdateAsync(user, ct);
        await AuditAsync("Redefinir senha", user.Id, $"{user.UserName} · troca obrigatória no próximo login: {(user.MustChangePassword ? "sim" : "não")}", ct);
        return Result.Success();
    }

    public async Task<Result> UnlockUserAsync(Guid userId, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageUsers);
        if (auth.IsFailure)
        {
            return auth;
        }

        if (await users.GetAsync(userId, ct) is not { } user)
        {
            return Error.NotFound("Usuário", "O usuário não existe mais.");
        }

        user.FailedLoginCount = 0;
        user.LockedUntil = null;
        await users.UpdateAsync(user, ct);
        await AuditAsync("Desbloquear usuário", user.Id, user.UserName, ct);
        return Result.Success();
    }

    public async Task<Result<UserGroup>> SaveGroupAsync(UserGroup group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        var auth = session.Require(Permission.ManageUsers);
        if (auth.IsFailure)
        {
            return Result<UserGroup>.Failure(auth.Errors);
        }

        group.Name = group.Name?.Trim() ?? string.Empty;
        group.Description = string.IsNullOrWhiteSpace(group.Description) ? null : group.Description.Trim();
        group.Permissions = group.Permissions.Distinct().Order().ToList();
        var errors = group.Validate().ToList();
        if (errors.Count == 0 && await groups.NameExistsAsync(group.Name, group.Id, ct))
        {
            errors.Add(Error.Validation("Name", $"Já existe o grupo \"{group.Name}\"."));
        }

        if (errors.Count > 0)
        {
            return Result<UserGroup>.Failure(errors);
        }

        var existing = await groups.GetAsync(group.Id, ct);
        if (existing is not null && existing.Permissions.Contains(Permission.ManageUsers) && !group.Permissions.Contains(Permission.ManageUsers))
        {
            var byId = (await groups.ListAsync(ct)).ToDictionary(g => g.Id);
            byId[group.Id] = group;
            var remaining = (await users.ListAsync(ct)).Count(u => u.Active
                && RolePermissions.Effective(u, u.GroupId is { } g && byId.TryGetValue(g, out var grp) ? grp : null).Contains(Permission.ManageUsers));
            if (remaining == 0)
            {
                return Error.Validation("Permissions", "Sem \"Gerenciar usuários\" neste grupo não sobraria nenhum administrador ativo.");
            }
        }

        var now = clock.GetUtcNow();
        group.UpdatedAt = now;
        if (existing is null)
        {
            group.CreatedAt = now;
            await groups.AddAsync(group, ct);
        }
        else
        {
            group.CreatedAt = existing.CreatedAt;
            await groups.UpdateAsync(group, ct);
        }

        await audit.AddAsync(new AuditEntry(now, session.Current?.UserName, existing is null ? "Criar grupo de usuários" : "Alterar grupo de usuários", "Grupo de usuários", group.Id.ToString(),
            $"{group.Name} · {string.Join(", ", group.Permissions)}"), ct);
        return group;
    }

    public async Task<Result> DeleteGroupAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageUsers);
        if (auth.IsFailure)
        {
            return auth;
        }

        if (await groups.GetAsync(id, ct) is not { } group)
        {
            return Error.NotFound("Grupo", "O grupo não existe mais.");
        }

        var count = await users.CountInGroupAsync(id, ct);
        if (count > 0)
        {
            return Error.Conflict("Grupo", $"O grupo \"{group.Name}\" tem {count} usuário(s). Mude-os de grupo antes de excluir.");
        }

        await groups.DeleteAsync(id, ct);
        await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, "Excluir grupo de usuários", "Grupo de usuários", id.ToString(), group.Name), ct);
        return Result.Success();
    }

    /// <summary>Depois da alteração precisa sobrar ao menos um usuário ativo com "Gerenciar usuários".</summary>
    private async Task<Result> EnsureAdministratorRemainsAsync(User changed, UserGroup? changedGroup, CancellationToken ct)
    {
        var byId = (await groups.ListAsync(ct)).ToDictionary(g => g.Id);
        var all = (await users.ListAsync(ct)).Where(u => u.Id != changed.Id).Append(changed);
        var admins = all.Count(u => u.Active && RolePermissions.Effective(u, u.Id == changed.Id ? changedGroup : u.GroupId is { } g && byId.TryGetValue(g, out var grp) ? grp : null)
            .Contains(Permission.ManageUsers));
        return admins > 0 ? Result.Success() : Error.Validation("Role", "Esta alteração deixaria o sistema sem nenhum usuário ativo que gerencie usuários.");
    }

    private async Task<UserGroup?> GroupOfAsync(User user, CancellationToken ct) => user.GroupId is { } id ? await groups.GetAsync(id, ct) : null;

    private static string Describe(User user, UserGroup? group) =>
        $"{user.UserName} ({user.FullName}) · perfil: {group?.Name ?? user.Role.DisplayName()} · {(user.Active ? "ativo" : "desativado")}";

    private Task AuditAsync(string action, Guid id, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, "Usuário", id.ToString(), details), ct);
}
