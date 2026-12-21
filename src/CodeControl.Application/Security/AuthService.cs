using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;
using Microsoft.Extensions.Logging;

namespace CodeControl.Application.Security;

public sealed record InitialAdminRequest(string UserName, string FullName, string Password, string PasswordConfirmation);

/// <summary>Primeira execução, login e bloqueio por tentativas inválidas.</summary>
public sealed partial class AuthService(
    IUserRepository users,
    IPasswordHasher hasher,
    IAccessLogRepository accessLog,
    IAuditRepository audit,
    IUserSession session,
    TimeProvider clock,
    ILogger<AuthService> logger)
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);

    /// <summary>Verdadeiro enquanto nenhum usuário existir: a interface deve pedir a criação do administrador.</summary>
    public async Task<bool> IsSetupRequiredAsync(CancellationToken ct = default) => await users.CountAsync(ct) == 0;

    public async Task<Result<AuthenticatedUser>> CreateInitialAdministratorAsync(InitialAdminRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await IsSetupRequiredAsync(ct))
        {
            // Impede que alguém use a tela de primeira execução para criar um segundo administrador.
            return Error.Conflict("Setup", "O administrador já foi criado. Faça login.");
        }

        var errors = UserValidator.ValidateUserName(request.UserName)
            .Concat(UserValidator.ValidatePassword(request.Password, request.PasswordConfirmation))
            .ToList();
        if (string.IsNullOrWhiteSpace(request.FullName))
        {
            errors.Add(Error.Validation("FullName", "Informe o nome completo."));
        }

        if (errors.Count > 0)
        {
            return Result<AuthenticatedUser>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        var user = new User
        {
            UserName = request.UserName.Trim(),
            FullName = request.FullName.Trim(),
            Role = UserRole.Administrator,
            PasswordHash = hasher.Hash(request.Password),
            CreatedAt = now,
            LastLoginAt = now,
        };
        await users.AddAsync(user, ct);
        await audit.AddAsync(new AuditEntry(now, user.UserName, "Criar administrador", "Usuário", user.Id.ToString(), null), ct);
        LogAdminCreated(logger, user.UserName);

        var authenticated = ToAuthenticated(user);
        session.SignIn(authenticated);
        return authenticated;
    }

    public async Task<Result<AuthenticatedUser>> LoginAsync(string userName, string password, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var name = userName?.Trim() ?? string.Empty;
        var user = name.Length == 0 ? null : await users.GetByUserNameAsync(name, ct);

        // Mensagem genérica: não revelar se o usuário existe.
        const string invalid = "Usuário ou senha inválidos.";

        if (user is null || !user.Active)
        {
            await RegisterAccessAsync(name, false, user is null ? "Usuário inexistente" : "Usuário desativado", now, ct);
            return Error.Unauthorized(invalid);
        }

        if (user.LockedUntil is { } lockedUntil && lockedUntil > now)
        {
            await RegisterAccessAsync(name, false, "Usuário bloqueado", now, ct);
            var minutes = Math.Max(1, (int)Math.Ceiling((lockedUntil - now).TotalMinutes));
            return Error.Unauthorized($"Usuário bloqueado por excesso de tentativas. Tente novamente em {minutes} minuto(s).");
        }

        if (!hasher.Verify(password ?? string.Empty, user.PasswordHash))
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= MaxFailedAttempts)
            {
                user.LockedUntil = now + LockoutDuration;
                user.FailedLoginCount = 0;
                LogUserLocked(logger, user.UserName);
            }

            await users.UpdateAsync(user, ct);
            await RegisterAccessAsync(name, false, "Senha inválida", now, ct);
            return Error.Unauthorized(invalid);
        }

        user.FailedLoginCount = 0;
        user.LockedUntil = null;
        user.LastLoginAt = now;
        await users.UpdateAsync(user, ct);
        await RegisterAccessAsync(user.UserName, true, null, now, ct);
        LogLogin(logger, user.UserName);

        var authenticated = ToAuthenticated(user);
        session.SignIn(authenticated);
        return authenticated;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (session.Current is { } current)
        {
            await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), current.UserName, "Encerrar sessão", "Usuário", current.Id.ToString(), null), ct);
        }

        session.SignOut();
    }

    private Task RegisterAccessAsync(string userName, bool success, string? reason, DateTimeOffset now, CancellationToken ct) =>
        accessLog.AddAsync(new AccessLogEntry(now, userName, success, reason, Environment.MachineName), ct);

    private static AuthenticatedUser ToAuthenticated(User user) => new(user.Id, user.UserName, user.FullName, user.Role);

    [LoggerMessage(Level = LogLevel.Information, Message = "Administrador inicial '{UserName}' criado.")]
    private static partial void LogAdminCreated(ILogger logger, string userName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Usuário '{UserName}' entrou no sistema.")]
    private static partial void LogLogin(ILogger logger, string userName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Usuário '{UserName}' bloqueado por excesso de tentativas de login.")]
    private static partial void LogUserLocked(ILogger logger, string userName);
}
