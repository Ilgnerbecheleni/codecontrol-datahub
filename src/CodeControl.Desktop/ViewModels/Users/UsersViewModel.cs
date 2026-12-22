using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Users;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Users;

public sealed class UserRow(UserSummary u)
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;

    public UserSummary User { get; } = u;

    public string UserName => User.UserName;

    public string FullName => User.FullName;

    public string Profile => User.ProfileName;

    public string Status => !User.Active ? "Desativado" : User.Locked ? "Bloqueado (tentativas)" : User.MustChangePassword ? "Ativo · trocar senha" : "Ativo";

    /// <summary>ok, warn, off (cor da situação).</summary>
    public string StatusKind => !User.Active ? "off" : User.Locked || User.MustChangePassword ? "warn" : "ok";

    public bool Locked => User.Locked;

    public string LastLogin => User.LastLoginAt?.ToLocalTime().ToString("dd/MM/yyyy HH:mm", C) ?? "nunca";

    public string Permissions => User.Permissions.Count.ToString(C) + " de " + Enum.GetValues<Permission>().Length.ToString(C);

    public string ToggleText => User.Active ? "Desativar" : "Reativar";
}

public sealed class UserGroupRow(UserGroup g, int users)
{
    public UserGroup Group { get; } = g;

    public string Name => Group.Name;

    public string Description => Group.Description ?? string.Empty;

    public string Permissions => string.Join(", ", Group.Permissions.Select(p => p.DisplayName()));

    public string Count => Group.Permissions.Count.ToString(CultureInfo.CurrentCulture);

    public string Users => users.ToString(CultureInfo.CurrentCulture);
}

public sealed record AccessLogRow(string Time, string UserName, bool Success, string Result, string Machine);

public sealed record AuditLogRow(string Time, string UserName, string Action, string Entity, string Details);

/// <summary>Usuários, grupos com permissões granulares, histórico de acessos e auditoria (seção 24).</summary>
public sealed partial class UsersViewModel : DocumentViewModel
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;
    private readonly UserManagementService _users;
    private readonly IUserSession _session;
    private readonly IDialogService _dialogs;
    private readonly SecurityPolicyService _policy;
    private IReadOnlyList<AuditEntry> _audit = [];

    public UsersViewModel(UserManagementService users, IUserSession session, IDialogService dialogs, SecurityPolicyService policy)
        : base("users", "Usuários", "\uE716")
    {
        _policy = policy;
        _users = users;
        _session = session;
        _dialogs = dialogs;
    }

    public ObservableCollection<UserRow> Users { get; } = [];

    public ObservableCollection<UserGroupRow> Groups { get; } = [];

    public ObservableCollection<AccessLogRow> Accesses { get; } = [];

    public ObservableCollection<AuditLogRow> Audit { get; } = [];

    public bool CanManage => _users.CanManage;

    public bool CanViewAudit => _users.CanViewAudit;

    public string CurrentUserText => _session.Current is { } u ? $"Você está conectado como {u.FullName} ({u.UserName}) · {u.ProfileName}" : string.Empty;

    [ObservableProperty]
    private bool _showUsers = true;

    [ObservableProperty]
    private bool _showGroups;

    [ObservableProperty]
    private bool _showAccess;

    [ObservableProperty]
    private bool _showAudit;

    [ObservableProperty]
    private UserRow? _selectedUser;

    [ObservableProperty]
    private string? _auditSearch;

    [ObservableProperty]
    private string _auditText = string.Empty;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private string _inactivityMinutes = SecurityPolicyService.DefaultInactivityMinutes.ToString(C);

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _messageSuccess = true;

    protected override async Task LoadAsync()
    {
        InactivityMinutes = (await _policy.GetInactivityMinutesAsync()).ToString(C);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task SaveInactivityAsync()
    {
        if (!int.TryParse(InactivityMinutes, NumberStyles.Integer, C, out var minutes))
        {
            Show(false, "Informe um número inteiro de minutos (0 desliga o bloqueio).");
            return;
        }

        var result = await _policy.SetInactivityMinutesAsync(minutes);
        Show(result.IsSuccess, result.IsSuccess
            ? minutes == 0 ? "Bloqueio por inatividade desligado." : $"A sessão será bloqueada após {minutes} minuto(s) sem uso."
            : result.ErrorMessage);
    }

    public async Task ReloadAsync()
    {
        var users = await _users.ListUsersAsync();
        Users.Clear();
        foreach (var u in users)
        {
            Users.Add(new UserRow(u));
        }

        var counts = users.Where(u => u.GroupId is not null).GroupBy(u => u.GroupId!.Value).ToDictionary(g => g.Key, g => g.Count());
        Groups.Clear();
        foreach (var g in await _users.ListGroupsAsync())
        {
            Groups.Add(new UserGroupRow(g, counts.GetValueOrDefault(g.Id)));
        }

        SummaryText = $"{users.Count(u => u.Active)} ativo(s) · {users.Count(u => !u.Active)} desativado(s) · {users.Count(u => u.Locked)} bloqueado(s) · {Groups.Count} grupo(s)";
        if (CanViewAudit)
        {
            await ReloadLogsAsync();
        }
    }

    [RelayCommand]
    public async Task ReloadLogsAsync()
    {
        var access = await _users.ListAccessAsync(500);
        Accesses.Clear();
        foreach (var a in access.IsSuccess ? access.Value : [])
        {
            Accesses.Add(new AccessLogRow(a.Timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", C), a.UserName, a.Success, a.Success ? "Entrou" : a.Reason ?? "Recusado", a.Machine ?? string.Empty));
        }

        var audit = await _users.ListAuditAsync(2000);
        _audit = audit.IsSuccess ? audit.Value : [];
        FilterAudit();
    }

    partial void OnAuditSearchChanged(string? value) => FilterAudit();

    private void FilterAudit()
    {
        var term = AuditSearch?.Trim();
        var rows = string.IsNullOrEmpty(term)
            ? _audit
            : _audit.Where(a => Contains(a.UserName, term) || Contains(a.Action, term) || Contains(a.EntityType, term) || Contains(a.Details, term)).ToList();
        Audit.Clear();
        foreach (var a in rows)
        {
            Audit.Add(new AuditLogRow(a.Timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", C), a.UserName ?? "sistema", a.Action, a.EntityType, a.Details ?? string.Empty));
        }

        AuditText = $"{Audit.Count} de {_audit.Count} registro(s) recentes";

        static bool Contains(string? text, string term) => text?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true;
    }

    [RelayCommand]
    private async Task NewUserAsync()
    {
        if (await _dialogs.EditAsync<UserEditorViewModel>(vm => vm.InitializeAsync(null), 780, 600) is { } vm)
        {
            Show(true, $"Usuário \"{vm.UserName.Trim()}\" criado. Ele troca a senha no primeiro login.");
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditUserAsync(UserRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<UserEditorViewModel>(vm => vm.InitializeAsync(row.User), 780, 560) is not null)
        {
            Show(true, $"Usuário \"{row.UserName}\" alterado. As permissões novas valem no próximo login dele.");
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task ResetPasswordAsync(UserRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<PasswordEditorViewModel>(vm =>
            {
                vm.Initialize(row.User);
                return Task.CompletedTask;
            }, 520, 420) is not null)
        {
            Show(true, $"Senha de \"{row.UserName}\" redefinida.");
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task UnlockAsync(UserRow? row)
    {
        if (row is null)
        {
            return;
        }

        var result = await _users.UnlockUserAsync(row.User.Id);
        Show(result.IsSuccess, result.IsSuccess ? $"\"{row.UserName}\" desbloqueado." : result.ErrorMessage);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task ToggleActiveAsync(UserRow? row)
    {
        if (row is null)
        {
            return;
        }

        var u = row.User;
        if (u.Active && !_dialogs.Confirm("Desativar usuário", $"Desativar \"{u.UserName}\"? Ele não consegue mais entrar; o histórico e a auditoria continuam.", "Desativar", danger: true))
        {
            return;
        }

        var result = await _users.SaveUserAsync(new UserForm(u.Id, u.UserName, u.FullName, u.Role, u.GroupId, !u.Active), null, null);
        Show(result.IsSuccess, result.IsSuccess ? $"\"{u.UserName}\" {(u.Active ? "desativado" : "reativado")}." : result.ErrorMessage);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task NewGroupAsync()
    {
        if (await _dialogs.EditAsync<UserGroupEditorViewModel>(vm =>
            {
                vm.Initialize(null);
                return Task.CompletedTask;
            }, 640, 760) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditGroupAsync(UserGroupRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<UserGroupEditorViewModel>(vm =>
            {
                vm.Initialize(row.Group);
                return Task.CompletedTask;
            }, 640, 760) is not null)
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(UserGroupRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir grupo", $"Excluir o grupo \"{row.Name}\"?", "Excluir", danger: true))
        {
            return;
        }

        var result = await _users.DeleteGroupAsync(row.Group.Id);
        Show(result.IsSuccess, result.IsSuccess ? $"Grupo \"{row.Name}\" excluído." : result.ErrorMessage);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task ChangeOwnPasswordAsync()
    {
        if (await _dialogs.EditAsync<PasswordEditorViewModel>(vm =>
            {
                vm.Initialize(null);
                return Task.CompletedTask;
            }, 520, 480) is not null)
        {
            Show(true, "Sua senha foi alterada.");
        }
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    private void Show(bool success, string? message)
    {
        MessageSuccess = success;
        Message = message;
    }
}
