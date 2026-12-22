using System.Collections.ObjectModel;
using System.Windows.Input;
using CodeControl.Application.Security;
using CodeControl.Core.Users;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Users;

/// <summary>Perfil escolhido no cadastro: um dos quatro padrão ou um grupo personalizado.</summary>
public sealed record ProfileChoice(UserRole Role, Guid? GroupId, string Text, IReadOnlySet<Permission> Permissions)
{
    public override string ToString() => Text;
}

public sealed class PermissionItem(Permission permission, bool isChecked) : ObservableObject
{
    private bool _isChecked = isChecked;

    public Permission Permission { get; } = permission;

    public string Name => Permission.DisplayName();

    public string Category => Permission.Category();

    public bool IsChecked
    {
        get => _isChecked;
        set => SetProperty(ref _isChecked, value);
    }
}

/// <summary>Cadastro e edição de usuário. A senha (só na criação) vem das PasswordBox pela view.</summary>
public sealed partial class UserEditorViewModel(UserManagementService users) : ObservableObject, IEditorDialog
{
    private UserSummary? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE77B";

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<ProfileChoice> Profiles { get; } = [];

    public ObservableCollection<string> PermissionPreview { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public bool IsNew => _original is null;

    public string SaveText => IsNew ? "Criar usuário" : "Salvar usuário";

    public string? Password { get; set; }

    public string? PasswordConfirmation { get; set; }

    [ObservableProperty]
    private string _windowTitle = "Novo usuário";

    [ObservableProperty]
    private string _userName = string.Empty;

    [ObservableProperty]
    private string _fullName = string.Empty;

    [ObservableProperty]
    private ProfileChoice? _selectedProfile;

    [ObservableProperty]
    private bool _active = true;

    public async Task InitializeAsync(UserSummary? user)
    {
        _original = user;
        foreach (var role in Enum.GetValues<UserRole>())
        {
            Profiles.Add(new ProfileChoice(role, null, role.DisplayName() + " (perfil padrão)", RolePermissions.Of(role)));
        }

        foreach (var group in await users.ListGroupsAsync())
        {
            Profiles.Add(new ProfileChoice(UserRole.Viewer, group.Id, group.Name + " (grupo)", group.Permissions.ToHashSet()));
        }

        if (user is null)
        {
            SelectedProfile = Profiles.First(p => p.GroupId is null && p.Role == UserRole.Operator);
            return;
        }

        WindowTitle = $"Editar usuário — {user.UserName}";
        UserName = user.UserName;
        FullName = user.FullName;
        Active = user.Active;
        SelectedProfile = Profiles.FirstOrDefault(p => user.GroupId is { } g ? p.GroupId == g : p.GroupId is null && p.Role == user.Role) ?? Profiles[0];
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(SaveText));
    }

    partial void OnSelectedProfileChanged(ProfileChoice? value)
    {
        PermissionPreview.Clear();
        foreach (var permission in value?.Permissions.Order() ?? Enumerable.Empty<Permission>())
        {
            PermissionPreview.Add(permission.DisplayName());
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var profile = SelectedProfile ?? Profiles[0];
        var form = new UserForm(_original?.Id, UserName, FullName, profile.GroupId is null ? profile.Role : _original?.Role ?? UserRole.Viewer, profile.GroupId, Active);
        var result = await users.SaveUserAsync(form, Password, PasswordConfirmation);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}

/// <summary>Grupo de usuários com permissões marcadas uma a uma.</summary>
public sealed partial class UserGroupEditorViewModel(UserManagementService users) : ObservableObject, IEditorDialog
{
    private UserGroup? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE902";

    public string SaveText => "Salvar grupo";

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<PermissionItem> Permissions { get; } = [];

    public IReadOnlyList<Option<UserRole>> Templates { get; } = Enum.GetValues<UserRole>().Select(r => new Option<UserRole>(r, r.DisplayName())).ToList();

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    [ObservableProperty]
    private string _windowTitle = "Novo grupo de usuários";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string? _description;

    public void Initialize(UserGroup? group)
    {
        _original = group;
        var selected = group?.Permissions.ToHashSet() ?? [Permission.ViewData];
        foreach (var permission in Enum.GetValues<Permission>().OrderBy(p => p.Category(), StringComparer.Ordinal).ThenBy(p => (int)p))
        {
            Permissions.Add(new PermissionItem(permission, selected.Contains(permission)));
        }

        if (group is null)
        {
            return;
        }

        WindowTitle = $"Editar grupo — {group.Name}";
        Name = group.Name;
        Description = group.Description;
    }

    /// <summary>Começa pelas permissões de um perfil padrão e ajusta a partir daí.</summary>
    [RelayCommand]
    private void ApplyTemplate(Option<UserRole>? template)
    {
        if (template is null)
        {
            return;
        }

        var set = RolePermissions.Of(template.Value);
        foreach (var item in Permissions)
        {
            item.IsChecked = set.Contains(item.Permission);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var group = new UserGroup
        {
            Id = _original?.Id ?? Guid.CreateVersion7(),
            Name = Name,
            Description = Description,
            Permissions = Permissions.Where(p => p.IsChecked).Select(p => p.Permission).ToList(),
        };
        var result = await users.SaveGroupAsync(group);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}

/// <summary>Troca da própria senha (pede a atual) ou redefinição pelo administrador.</summary>
public sealed partial class PasswordEditorViewModel(UserManagementService users, AuthService auth) : ObservableObject, IEditorDialog
{
    private Guid? _resetUserId;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE8D7";

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public string? CurrentPassword { get; set; }

    public string? NewPassword { get; set; }

    public string? Confirmation { get; set; }

    public bool IsOwn => _resetUserId is null;

    [ObservableProperty]
    private string _windowTitle = "Alterar minha senha";

    [ObservableProperty]
    private string _saveText = "Alterar senha";

    [ObservableProperty]
    private string _hint = "Mínimo de 8 caracteres, com letras e números.";

    /// <summary>Nulo = trocar a própria senha.</summary>
    public void Initialize(UserSummary? resetFor, bool forced = false)
    {
        if (resetFor is not null)
        {
            _resetUserId = resetFor.Id;
            WindowTitle = $"Redefinir senha — {resetFor.UserName}";
            SaveText = "Redefinir senha";
            Hint = "O usuário vai trocar esta senha no próximo login. Mínimo de 8 caracteres, com letras e números. O usuário também é desbloqueado.";
        }
        else if (forced)
        {
            WindowTitle = "Troque sua senha para continuar";
            Hint = "A senha atual foi definida pelo administrador. Escolha uma senha só sua: mínimo de 8 caracteres, com letras e números.";
        }

        OnPropertyChanged(nameof(IsOwn));
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var result = _resetUserId is { } id
            ? await users.ResetPasswordAsync(id, NewPassword ?? string.Empty, Confirmation ?? string.Empty)
            : await auth.ChangeOwnPasswordAsync(CurrentPassword ?? string.Empty, NewPassword ?? string.Empty, Confirmation ?? string.Empty);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
