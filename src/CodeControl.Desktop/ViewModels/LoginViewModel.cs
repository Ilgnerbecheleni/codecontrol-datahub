using CodeControl.Application.Security;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

/// <summary>Tela de primeira execução (criar administrador) e de login.</summary>
public sealed partial class LoginViewModel(AuthService auth, LayoutStore layout) : ObservableObject
{
    public event EventHandler? Authenticated;

    public event EventHandler? CloseRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(SubHeading), nameof(SubmitText))]
    private bool _isSetup;

    [ObservableProperty]
    private string _userName = string.Empty;

    [ObservableProperty]
    private string _fullName = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    private bool _isBusy;

    // Senhas vêm do PasswordBox pelo code-behind (o WPF não permite binding de senha, por segurança).
    public string Password { get; set; } = string.Empty;

    public string PasswordConfirmation { get; set; } = string.Empty;

    public string Heading => IsSetup ? "Bem-vindo ao CodeControl DataHub" : "Entrar";

    public string SubHeading => IsSetup
        ? "Primeira execução: crie a conta de administrador. Não existem credenciais padrão."
        : "Informe suas credenciais para acessar o sistema.";

    public string SubmitText => IsSetup ? "Criar administrador e entrar" : "Entrar";

    public string Version { get; } = AppInfo.Version;

    public async Task InitializeAsync()
    {
        IsSetup = await auth.IsSetupRequiredAsync();
        if (!IsSetup && layout.Current.LastUserName is { } last)
        {
            UserName = last;
        }
    }

    private bool CanSubmit() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var result = IsSetup
                ? await auth.CreateInitialAdministratorAsync(new InitialAdminRequest(UserName, FullName, Password, PasswordConfirmation))
                : await auth.LoginAsync(UserName, Password);

            if (result.IsFailure)
            {
                ErrorMessage = result.ErrorMessage;
                return;
            }

            layout.Current.LastUserName = result.Value.UserName;
            Authenticated?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Exit() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
