using System.Windows;
using CodeControl.Application.Security;
using CodeControl.Core.Users;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Users;
using CodeControl.Desktop.Views;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 8 no teste de fumaça: cria grupo e usuários pelos serviços das telas, confere que o serviço recusa
/// comandos de quem não tem permissão, e captura usuários, grupos, acessos, auditoria, editores e o bloqueio.
/// </summary>
internal sealed partial class SmokeTest
{
    private const string OperatorPassword = "Operador2026";

    private async Task CaptureUsersAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        var users = services.GetRequiredService<UserManagementService>();
        var auth = services.GetRequiredService<AuthService>();

        var group = await users.SaveGroupAsync(new UserGroup
        {
            Name = "Manutenção elétrica",
            Description = "Dispositivos e variáveis, sem escrita nos equipamentos",
            Permissions = [Permission.ViewData, Permission.ManageDevices, Permission.ManageVariables, Permission.AcknowledgeAlarms, Permission.ExportData],
        });
        Check(group.IsSuccess, "Criar grupo de usuários: " + group.ErrorMessage);

        async Task<UserSummary?> Create(string login, string name, UserRole role, Guid? groupId, bool active = true)
        {
            var result = await users.SaveUserAsync(new UserForm(null, login, name, role, groupId, true), OperatorPassword, OperatorPassword);
            Check(result.IsSuccess, $"Criar usuário '{login}': {result.ErrorMessage}");
            if (result.IsSuccess && !active)
            {
                result = await users.SaveUserAsync(new UserForm(result.Value.Id, login, name, role, groupId, false), null, null);
                Check(result.IsSuccess, $"Desativar '{login}': {result.ErrorMessage}");
            }

            return result.IsSuccess ? result.Value : null;
        }

        await Create("joao.operador", "João Pereira", UserRole.Operator, null);
        await Create("maria.eletrica", "Maria Souza", UserRole.Viewer, group.IsSuccess ? group.Value.Id : null);
        await Create("ana.engenharia", "Ana Lima", UserRole.Engineer, null);
        await Create("carlos.antigo", "Carlos Mendes", UserRole.Viewer, null, active: false);

        // O serviço confere a permissão de quem pede: o operador não escreve, o visualizador não para a aquisição.
        var runtime = services.GetRequiredService<CodeControl.Contracts.IRuntimeClient>();
        var session = services.GetRequiredService<IUserSession>();
        var admin = session.Current!;
        if (runtime.HostKind == CodeControl.Contracts.RuntimeHostKind.Service)
        {
            session.SignIn(new AuthenticatedUser(admin.Id, "carlos.antigo", "Carlos Mendes", UserRole.Administrator));
            try
            {
                await runtime.PauseAsync();
                RecordFailure("O serviço deveria recusar 'pausar' de um usuário desativado (mesmo com a interface dizendo que é administrador).");
                session.SignIn(admin);
                await runtime.StartAsync();
            }
            catch (InvalidOperationException ex)
            {
                Check(ex.Message.Contains("recusado", StringComparison.OrdinalIgnoreCase), "Recusa inesperada do serviço: " + ex.Message);
                Log("Serviço recusou comando de usuário desativado: " + ex.Message);
            }
            finally
            {
                session.SignIn(admin);
            }
        }

        // Login real do operador: troca obrigatória de senha e permissões efetivas.
        var login = await auth.LoginAsync("joao.operador", OperatorPassword);
        Check(login.IsSuccess && login.Value.MustChangePassword && !login.Value.Has(Permission.ManageDevices) && login.Value.Has(Permission.AcknowledgeAlarms),
            "Operador: troca obrigatória de senha e só as permissões do perfil.");
        session.SignIn(admin);

        shell.Open("users");
        await Task.Delay(1500);
        if (shell.SelectedDocument is not UsersViewModel page)
        {
            RecordFailure("A tela Usuários não abriu.");
            return;
        }

        await page.ReloadAsync();
        Check(page.Users.Count == 5, $"Esperados 5 usuários na tela, encontrados {page.Users.Count}.");
        Check(page.Users.Any(u => u.UserName == "maria.eletrica" && u.Profile == "Manutenção elétrica"), "A usuária do grupo deveria mostrar o grupo como perfil.");
        await CaptureAsync(window, "90-usuarios.png");

        page.ShowUsers = false;
        page.ShowGroups = true;
        await Task.Delay(700);
        await CaptureAsync(window, "91-usuarios-grupos.png");

        page.ShowGroups = false;
        page.ShowAccess = true;
        await Task.Delay(700);
        Check(page.Accesses.Any(a => a.UserName == "joao.operador" && a.Success), "O histórico de acessos deveria ter o login do operador.");
        await CaptureAsync(window, "92-usuarios-acessos.png");

        page.ShowAccess = false;
        page.ShowAudit = true;
        page.AuditSearch = "usuário";
        await Task.Delay(700);
        Check(page.Audit.Any(a => a.Action == "Criar usuário"), "A auditoria deveria registrar a criação de usuários.");
        Check(page.Audit.All(a => !a.Details.Contains(OperatorPassword, StringComparison.Ordinal)), "A auditoria nunca pode conter senha.");
        await CaptureAsync(window, "93-usuarios-auditoria.png");
        page.AuditSearch = null;
        page.ShowAudit = false;
        page.ShowUsers = true;

        var maria = page.Users.First(u => u.UserName == "maria.eletrica").User;
        var editor = services.GetRequiredService<UserEditorViewModel>();
        await editor.InitializeAsync(maria);
        await CaptureDialogAsync(new EditorDialogWindow { DataContext = editor, Owner = window, Width = 780, Height = 560 }, "94-editor-usuario.png");

        var groupEditor = services.GetRequiredService<UserGroupEditorViewModel>();
        groupEditor.Initialize(group.IsSuccess ? group.Value : null);
        await CaptureDialogAsync(new EditorDialogWindow { DataContext = groupEditor, Owner = window, Width = 640, Height = 760 }, "95-editor-grupo-usuarios.png");

        var lockVm = services.GetRequiredService<LockViewModel>();
        lockVm.Reason = "Sessão bloqueada após 15 minuto(s) sem uso.";
        lockVm.Password = "senha-errada-9";
        var lockWindow = new LockWindow(lockVm) { Owner = window };
        lockWindow.AllowClose();
        await lockVm.UnlockCommand.ExecuteAsync(null);
        Check(lockVm.Error is not null, "Desbloquear com senha errada deveria mostrar erro.");
        await CaptureDialogAsync(lockWindow, "96-sessao-bloqueada.png");
        Check(session.Current?.UserName == "admin", "A sessão do administrador deveria continuar após a tentativa errada.");
    }
}

internal sealed partial class SmokeTest
{
    /// <summary>As calculadas chegam a GOOD e batem com a conta feita aqui com os mesmos valores do motor.</summary>
    private async Task CheckCalculatedAsync(IServiceProvider services, CodeControl.Contracts.IRuntimeClient runtime)
    {
        var all = await services.GetRequiredService<CodeControl.Application.Variables.VariableService>().ListAsync();
        Guid Id(string name) => all.First(v => v.Name == name).Id;
        var deviation = Id("Desvio do setpoint");
        var above = Id("Forno acima do setpoint");
        var ok = await WaitAsync(() => runtime.GetVariableSnapshots().Count(s => (s.VariableId == deviation || s.VariableId == above) && s.Quality == CodeControl.Core.Values.DataQuality.Good) == 2, TimeSpan.FromSeconds(15));
        Check(ok, "As variáveis calculadas deveriam chegar a GOOD.");
        var snap = runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId);
        var d = snap[deviation].Value.Number;
        Check(snap[above].Value.Boolean == d > 0, $"'Forno acima do setpoint' ({snap[above].Value.Boolean}) deveria seguir o desvio ({d:0.0}).");
        Check(Math.Abs(d) <= 25, $"Desvio fora do esperado para a senoide 780–820 °C com setpoint 800: {d:0.0}.");
        Log($"Calculadas: desvio {d:0.0} °C, acima do setpoint: {snap[above].Value.Boolean}.");
    }
}
