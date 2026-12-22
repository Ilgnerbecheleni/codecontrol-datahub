using CodeControl.Core.Abstractions;
using CodeControl.Core.Users;
using CodeControl.Storage.Sqlite;
using Dapper;

namespace CodeControl.Storage.Repositories;

public sealed class UserRepository(ConfigDatabase db) : IUserRepository
{
    private const string SelectColumns =
        "SELECT Id, UserName, FullName, Role, PasswordHash, Active, FailedLoginCount, LockedUntil, CreatedAt, LastLoginAt, GroupId, MustChangePassword FROM Users";

    public Task<int> CountAsync(CancellationToken ct = default) =>
        db.RunAsync(c => (int)c.ExecuteScalar<long>("SELECT COUNT(1) FROM Users;"), ct);

    public Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.QuerySingleOrDefault<UserRow>($"{SelectColumns} WHERE NormalizedUserName = @name;", new { name = userName.ToNormalizedKey() }) is { } row
                ? Map(row)
                : null,
            ct);

    public Task<User?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.RunAsync(c => c.QuerySingleOrDefault<UserRow>($"{SelectColumns} WHERE Id = @id;", new { id = id.ToDb() }) is { } row ? Map(row) : null, ct);

    public Task<bool> UserNameExistsAsync(string userName, Guid? exceptId, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.ExecuteScalar<long>(
                "SELECT COUNT(1) FROM Users WHERE NormalizedUserName = @name AND (@except IS NULL OR Id <> @except);",
                new { name = userName.ToNormalizedKey(), except = exceptId?.ToDb() }) > 0,
            ct);

    public Task<int> CountInGroupAsync(Guid groupId, CancellationToken ct = default) =>
        db.RunAsync(c => (int)c.ExecuteScalar<long>("SELECT COUNT(1) FROM Users WHERE GroupId = @id;", new { id = groupId.ToDb() }), ct);

    public Task<IReadOnlyList<User>> ListAsync(CancellationToken ct = default) =>
        db.RunAsync<IReadOnlyList<User>>(c => c.Query<UserRow>($"{SelectColumns} ORDER BY UserName;").Select(Map).ToList(), ct);

    public Task AddAsync(User user, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                INSERT INTO Users (Id, UserName, NormalizedUserName, FullName, Role, PasswordHash, Active, FailedLoginCount, LockedUntil, CreatedAt, LastLoginAt, GroupId, MustChangePassword)
                VALUES (@Id, @UserName, @NormalizedUserName, @FullName, @Role, @PasswordHash, @Active, @FailedLoginCount, @LockedUntil, @CreatedAt, @LastLoginAt, @GroupId, @MustChangePassword);
                """,
                ToParameters(user)),
            ct);

    public Task UpdateAsync(User user, CancellationToken ct = default) =>
        db.RunAsync(
            c => c.Execute(
                """
                UPDATE Users SET UserName = @UserName, NormalizedUserName = @NormalizedUserName, FullName = @FullName, Role = @Role,
                    PasswordHash = @PasswordHash, Active = @Active, FailedLoginCount = @FailedLoginCount, LockedUntil = @LockedUntil,
                    LastLoginAt = @LastLoginAt, GroupId = @GroupId, MustChangePassword = @MustChangePassword
                WHERE Id = @Id;
                """,
                ToParameters(user)),
            ct);

    private static object ToParameters(User u) => new
    {
        Id = u.Id.ToDb(),
        u.UserName,
        NormalizedUserName = u.UserName.ToNormalizedKey(),
        u.FullName,
        Role = u.Role.ToString(),
        u.PasswordHash,
        u.Active,
        u.FailedLoginCount,
        LockedUntil = u.LockedUntil.ToDb(),
        CreatedAt = u.CreatedAt.ToDb(),
        LastLoginAt = u.LastLoginAt.ToDb(),
        GroupId = u.GroupId?.ToDb(),
        u.MustChangePassword,
    };

    private static User Map(UserRow r) => new()
    {
        Id = Guid.Parse(r.Id),
        UserName = r.UserName,
        FullName = r.FullName,
        Role = r.Role.ToEnum<UserRole>(),
        PasswordHash = r.PasswordHash,
        Active = r.Active != 0,
        FailedLoginCount = (int)r.FailedLoginCount,
        LockedUntil = r.LockedUntil.ToNullableDateTimeOffset(),
        CreatedAt = r.CreatedAt.ToDateTimeOffset(),
        LastLoginAt = r.LastLoginAt.ToNullableDateTimeOffset(),
        GroupId = r.GroupId is null ? null : Guid.Parse(r.GroupId),
        MustChangePassword = r.MustChangePassword != 0,
    };

    private sealed class UserRow
    {
        public string Id { get; set; } = string.Empty;

        public string UserName { get; set; } = string.Empty;

        public string FullName { get; set; } = string.Empty;

        public string Role { get; set; } = string.Empty;

        public string PasswordHash { get; set; } = string.Empty;

        public long Active { get; set; }

        public long FailedLoginCount { get; set; }

        public string? LockedUntil { get; set; }

        public string CreatedAt { get; set; } = string.Empty;

        public string? LastLoginAt { get; set; }

        public string? GroupId { get; set; }

        public long MustChangePassword { get; set; }
    }
}
