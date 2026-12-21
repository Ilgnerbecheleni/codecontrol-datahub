namespace CodeControl.Core.Users;

public enum UserRole
{
    Administrator,
    Engineer,
    Operator,
    Viewer,
}

public static class UserRoleExtensions
{
    public static string DisplayName(this UserRole role) => role switch
    {
        UserRole.Administrator => "Administrador",
        UserRole.Engineer => "Engenheiro",
        UserRole.Operator => "Operador",
        UserRole.Viewer => "Visualizador",
        _ => role.ToString(),
    };
}
