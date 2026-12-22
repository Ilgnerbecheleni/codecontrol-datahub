namespace CodeControl.Core.Users;

/// <summary>
/// Permissões granulares. Os quatro perfis padrão são conjuntos pré-definidos delas; grupos personalizados
/// escolhem as suas (seção 24). Novos valores entram sempre no fim: o banco grava o nome, não o número.
/// </summary>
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
    ManageMqtt,
    ManageStorage,
    ManageAlarms,
    ManageDashboards,
    ExportData,
    ViewAudit,
    ManageReports,
}

public static class RolePermissions
{
    private static readonly Dictionary<UserRole, HashSet<Permission>> Map = new()
    {
        [UserRole.Administrator] = [.. Enum.GetValues<Permission>()],
        [UserRole.Engineer] =
        [
            Permission.ViewData, Permission.ManageDevices, Permission.ManageVariables, Permission.ManageMqtt,
            Permission.ControlAcquisition, Permission.AcknowledgeAlarms, Permission.WriteValues,
            Permission.ManageAlarms, Permission.ManageDashboards, Permission.ExportData, Permission.ManageReports,
        ],
        [UserRole.Operator] = [Permission.ViewData, Permission.ControlAcquisition, Permission.AcknowledgeAlarms, Permission.ExportData],
        [UserRole.Viewer] = [Permission.ViewData],
    };

    public static bool Has(UserRole role, Permission permission) =>
        Map.TryGetValue(role, out var set) && set.Contains(permission);

    public static IReadOnlySet<Permission> Of(UserRole role) => Map.TryGetValue(role, out var set) ? set : new HashSet<Permission>();

    /// <summary>Permissões efetivas: as do grupo personalizado, se houver; senão as do perfil padrão.</summary>
    public static IReadOnlySet<Permission> Effective(User user, UserGroup? group)
    {
        ArgumentNullException.ThrowIfNull(user);
        return group is not null && user.GroupId == group.Id ? group.Permissions.ToHashSet() : Of(user.Role);
    }

    public static string DisplayName(this Permission permission) => permission switch
    {
        Permission.ViewData => "Ver dados, monitoramento e históricos",
        Permission.ManageDevices => "Cadastrar dispositivos",
        Permission.ManageVariables => "Cadastrar variáveis",
        Permission.ControlAcquisition => "Iniciar, pausar e parar a aquisição",
        Permission.AcknowledgeAlarms => "Reconhecer alarmes",
        Permission.WriteValues => "Escrever valores nos equipamentos",
        Permission.ManageUsers => "Gerenciar usuários e grupos",
        Permission.ManageSettings => "Configurações gerais",
        Permission.ManageMqtt => "Configurar MQTT (broker, conexões, republicação)",
        Permission.ManageStorage => "Configurar armazenamento e bancos externos",
        Permission.ManageAlarms => "Cadastrar alarmes e notificações",
        Permission.ManageDashboards => "Criar e editar dashboards",
        Permission.ExportData => "Exportar dados e relatórios",
        Permission.ViewAudit => "Ver auditoria e histórico de acessos",
        Permission.ManageReports => "Cadastrar relatórios programados",
        _ => permission.ToString(),
    };

    public static string Category(this Permission permission) => permission switch
    {
        Permission.ViewData or Permission.ExportData or Permission.ManageDashboards or Permission.ManageReports => "Visualização",
        Permission.ControlAcquisition or Permission.AcknowledgeAlarms or Permission.WriteValues => "Operação",
        Permission.ManageDevices or Permission.ManageVariables or Permission.ManageMqtt => "Engenharia",
        Permission.ManageAlarms or Permission.ManageStorage or Permission.ManageSettings => "Configuração",
        _ => "Administração",
    };
}
