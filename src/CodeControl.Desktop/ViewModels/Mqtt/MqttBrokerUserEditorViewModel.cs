using System.Collections.ObjectModel;
using System.Windows.Input;
using CodeControl.Application.Mqtt;
using CodeControl.Core.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

/// <summary>Linha editável de permissão por tópico.</summary>
public sealed partial class TopicPermissionRow : ObservableObject
{
    [ObservableProperty]
    private string _filter = "#";

    [ObservableProperty]
    private bool _canPublish = true;

    [ObservableProperty]
    private bool _canSubscribe = true;
}

/// <summary>Cria ou altera um usuário do broker interno. A senha vai direto para o hash; nunca é lida de volta.</summary>
public sealed partial class MqttBrokerUserEditorViewModel(MqttConfigurationService config) : ObservableObject, IEditorDialog
{
    private bool _isNew = true;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE77B";

    public string SaveText => "Salvar usuário";

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<TopicPermissionRow> Permissions { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    [ObservableProperty]
    private string _windowTitle = "Novo usuário do broker";

    [ObservableProperty]
    private bool _isNewUser = true;

    [ObservableProperty]
    private string _userName = string.Empty;

    /// <summary>Preenchida pelo PasswordBox (a senha não é exibida nem fica em binding de texto).</summary>
    public string? Password { get; set; }

    public string? ConfirmPassword { get; set; }

    [ObservableProperty]
    private bool _enabled = true;

    public string PasswordHint => IsNewUser
        ? $"Mínimo de {MqttConfigurationService.MinBrokerPasswordLength} caracteres. Guardada apenas como hash (PBKDF2)."
        : "Deixe em branco para manter a senha atual.";

    public Task InitializeAsync(MqttBrokerUser? user)
    {
        if (user is null)
        {
            Permissions.Add(new TopicPermissionRow());
            return Task.CompletedTask;
        }

        _isNew = false;
        IsNewUser = false;
        WindowTitle = $"Editar usuário do broker — {user.UserName}";
        UserName = user.UserName;
        Enabled = user.Enabled;
        foreach (var p in user.Permissions)
        {
            Permissions.Add(new TopicPermissionRow { Filter = p.Filter, CanPublish = p.CanPublish, CanSubscribe = p.CanSubscribe });
        }

        OnPropertyChanged(nameof(PasswordHint));
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void AddPermission() => Permissions.Add(new TopicPermissionRow { Filter = "dados/#", CanPublish = false });

    [RelayCommand]
    private void RemovePermission(TopicPermissionRow? row)
    {
        if (row is not null)
        {
            Permissions.Remove(row);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var password = string.IsNullOrEmpty(Password) ? null : Password;
        if (password != (string.IsNullOrEmpty(ConfirmPassword) ? null : ConfirmPassword))
        {
            ErrorList.Show(Errors, ["A confirmação não confere com a senha."]);
            return;
        }

        var permissions = Permissions.Select(p => new MqttTopicPermission(p.Filter.Trim(), p.CanPublish, p.CanSubscribe)).ToList();
        var result = await config.SaveBrokerUserAsync(UserName, password, permissions, Enabled, _isNew);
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
