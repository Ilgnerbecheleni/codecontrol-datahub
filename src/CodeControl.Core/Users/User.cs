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

    public bool Active { get; set; } = true;

    public int FailedLoginCount { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }
}
