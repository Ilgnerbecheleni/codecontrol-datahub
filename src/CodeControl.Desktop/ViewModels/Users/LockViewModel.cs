using CodeControl.Application.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Users;

/// <summary>Tela de sessão bloqueada: a aquisição continua; só a interface pede a senha de novo.</summary>
public sealed partial class LockViewModel(AuthService auth, IUserSession session) : ObservableObject
{
    public event EventHandler? Unlocked;

    public event EventHandler? SwitchUserRequested;

    public string UserText => session.Current is { } u ? $"{u.FullName} ({u.UserName})" : string.Empty;

    public string Reason { get; set; } = "Sessão bloqueada por inatividade.";

    public string? Password { get; set; }

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private bool _isBusy;

    [RelayCommand]
    private async Task UnlockAsync()
    {
        IsBusy = true;
        try
        {
            var result = await auth.UnlockAsync(Password ?? string.Empty);
            if (result.IsFailure)
            {
                Error = result.ErrorMessage;
                return;
            }

            Error = null;
            Unlocked?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SwitchUser() => SwitchUserRequested?.Invoke(this, EventArgs.Empty);
}
