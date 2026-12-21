namespace CodeControl.Core.Users;

/// <summary>Permissões granulares. Os perfis são conjuntos pré-definidos delas.</summary>
public enum Permission
{
    ViewData,
    ManageDevices,
    ManageVariables,
    ControlAcquisition,
    AcknowledgeAlarms,
    WriteValues,
    ManageUsers,
    ManageSettings,
}

public static class RolePermissions
{
    private static readonly Dictionary<UserRole, HashSet<Permission>> Map = new()
    {
        [UserRole.Administrator] = [.. Enum.GetValues<Permission>()],
        [UserRole.Engineer] =
        [
            Permission.ViewData, Permission.ManageDevices, Permission.ManageVariables,
            Permission.ControlAcquisition, Permission.AcknowledgeAlarms, Permission.WriteValues,
        ],
        [UserRole.Operator] = [Permission.ViewData, Permission.ControlAcquisition, Permission.AcknowledgeAlarms],
        [UserRole.Viewer] = [Permission.ViewData],
    };

    public static bool Has(UserRole role, Permission permission) =>
        Map.TryGetValue(role, out var set) && set.Contains(permission);
}
