using CodeControl.Application.Devices;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;
using CodeControl.Contracts.Ipc;
using Shouldly;

namespace CodeControl.IntegrationTests;

public sealed class UserManagementTests
{
    private const string Pass = "Operacao2026";

    [Fact]
    public async Task NewUser_MustChangePassword_OnFirstLogin_AndOldPasswordStopsWorking()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var users = env.Get<UserManagementService>();
        var auth = env.Get<AuthService>();

        var created = await users.SaveUserAsync(new UserForm(null, "joao.silva", "João Silva", UserRole.Operator, null, true), Pass, Pass);
        created.IsSuccess.ShouldBeTrue(created.ErrorMessage);
        created.Value.MustChangePassword.ShouldBeTrue();
        created.Value.Permissions.ShouldContain(Permission.AcknowledgeAlarms);
        created.Value.Permissions.ShouldNotContain(Permission.ManageDevices);

        await auth.LogoutAsync();
        var login = await auth.LoginAsync("joao.silva", Pass);
        login.IsSuccess.ShouldBeTrue();
        login.Value.MustChangePassword.ShouldBeTrue();

        (await auth.ChangeOwnPasswordAsync("errada123", "NovaSenha2026", "NovaSenha2026")).IsFailure.ShouldBeTrue();
        (await auth.ChangeOwnPasswordAsync(Pass, Pass, Pass)).IsFailure.ShouldBeTrue("a nova senha deve ser diferente");
        (await auth.ChangeOwnPasswordAsync(Pass, "NovaSenha2026", "NovaSenha2026")).IsSuccess.ShouldBeTrue();
        env.Get<IUserSession>().Current!.MustChangePassword.ShouldBeFalse();

        await auth.LogoutAsync();
        (await auth.LoginAsync("joao.silva", Pass)).IsFailure.ShouldBeTrue();
        (await auth.LoginAsync("joao.silva", "NovaSenha2026")).Value.MustChangePassword.ShouldBeFalse();
    }

    [Fact]
    public async Task Operator_CannotManageUsers_NorDevices()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var users = env.Get<UserManagementService>();
        (await users.SaveUserAsync(new UserForm(null, "operador", "Operador Turno", UserRole.Operator, null, true), Pass, Pass)).IsSuccess.ShouldBeTrue();
        await env.Get<AuthService>().LogoutAsync();
        await env.Get<AuthService>().LoginAsync("operador", Pass);

        var denied = await users.SaveUserAsync(new UserForm(null, "intruso", "Intruso", UserRole.Administrator, null, true), Pass, Pass);
        denied.IsFailure.ShouldBeTrue();
        denied.Errors[0].Kind.ShouldBe(ErrorKind.Forbidden);
        (await env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).IsFailure.ShouldBeTrue();
        (await users.ListAuditAsync(10)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task CustomGroup_ReplacesRolePermissions_AndCannotBeDeletedWhileInUse()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var users = env.Get<UserManagementService>();
        var group = await users.SaveGroupAsync(new UserGroup { Name = "Manutenção elétrica", Permissions = [Permission.ViewData, Permission.ManageDevices] });
        group.IsSuccess.ShouldBeTrue(group.ErrorMessage);
        (await users.SaveGroupAsync(new UserGroup { Name = "manutenção ELÉTRICA", Permissions = [Permission.ViewData] })).IsFailure.ShouldBeTrue("nome repetido");
        (await users.SaveGroupAsync(new UserGroup { Name = "Sem ver", Permissions = [Permission.ManageDevices] })).IsFailure.ShouldBeTrue("precisa de ViewData");

        var created = await users.SaveUserAsync(new UserForm(null, "eletricista", "Eletricista", UserRole.Viewer, group.Value.Id, true), Pass, Pass);
        created.Value.ProfileName.ShouldBe("Manutenção elétrica");
        (await users.DeleteGroupAsync(group.Value.Id)).IsFailure.ShouldBeTrue();

        await env.Get<AuthService>().LogoutAsync();
        var login = await env.Get<AuthService>().LoginAsync("eletricista", Pass);
        login.Value.Has(Permission.ManageDevices).ShouldBeTrue();
        login.Value.Has(Permission.ManageVariables).ShouldBeFalse();
        (await env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice())).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task LastAdministrator_CannotBeDemotedOrDeactivated_AndAdminCannotDeactivateSelf()
    {
        await using var env = TestEnvironment.Create();
        var admin = await env.SignInAdminAsync();
        var users = env.Get<UserManagementService>();

        (await users.SaveUserAsync(new UserForm(admin.Id, "admin", "Administrador", UserRole.Viewer, null, true), null, null)).IsFailure.ShouldBeTrue();
        (await users.SaveUserAsync(new UserForm(admin.Id, "admin", "Administrador", UserRole.Administrator, null, false), null, null)).IsFailure.ShouldBeTrue();

        var second = await users.SaveUserAsync(new UserForm(null, "admin2", "Segundo Admin", UserRole.Administrator, null, true), Pass, Pass);
        (await users.SaveUserAsync(new UserForm(admin.Id, "admin", "Administrador", UserRole.Engineer, null, true), null, null)).IsSuccess.ShouldBeTrue("com outro admin, pode rebaixar");
        (await users.SaveUserAsync(new UserForm(second.Value.Id, "admin2", "Segundo Admin", UserRole.Administrator, null, false), null, null)).IsFailure.ShouldBeTrue("admin2 virou o único administrador");
    }

    [Fact]
    public async Task ResetPassword_UnlocksUser_AndIsAuditedWithoutThePassword()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var users = env.Get<UserManagementService>();
        var auth = env.Get<AuthService>();
        var created = (await users.SaveUserAsync(new UserForm(null, "maria", "Maria", UserRole.Engineer, null, true), Pass, Pass)).Value;

        await auth.LogoutAsync();
        for (var i = 0; i < AuthService.MaxFailedAttempts; i++)
        {
            await auth.LoginAsync("maria", "senhaErrada1");
        }

        (await auth.LoginAsync("maria", Pass)).IsFailure.ShouldBeTrue("bloqueada");
        await env.SignInAdminAsync();
        (await users.ListUsersAsync()).Single(u => u.UserName == "maria").Locked.ShouldBeTrue();
        (await users.ResetPasswordAsync(created.Id, "Redefinida2026", "Redefinida2026")).IsSuccess.ShouldBeTrue();

        await auth.LogoutAsync();
        (await auth.LoginAsync("maria", "Redefinida2026")).Value.MustChangePassword.ShouldBeTrue();
        await env.SignInAdminAsync();
        var audit = (await users.ListAuditAsync(50)).Value;
        audit.ShouldContain(a => a.Action == "Redefinir senha");
        audit.ShouldAllBe(a => a.Details == null || !a.Details.Contains("Redefinida2026"));
        (await users.ListAccessAsync(50)).Value.ShouldContain(a => a.UserName == "maria" && !a.Success);
    }

    [Fact]
    public async Task Unlock_ChecksTheCurrentUsersPassword()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var auth = env.Get<AuthService>();
        (await auth.UnlockAsync("errada")).IsFailure.ShouldBeTrue();
        (await auth.UnlockAsync("Industria2026")).IsSuccess.ShouldBeTrue();
        env.Get<IUserSession>().Current!.UserName.ShouldBe("admin");
    }
}

public sealed class PipeAuthorizerTests
{
    [Fact]
    public async Task Service_ChecksPermissionOfTheInformedUser_AndLetsReadsThrough()
    {
        await using var env = TestEnvironment.Create();
        await env.SignInAdminAsync();
        var users = env.Get<UserManagementService>();
        (await users.SaveUserAsync(new UserForm(null, "visual", "Só leitura", UserRole.Viewer, null, true), "Leitura2026", "Leitura2026")).IsSuccess.ShouldBeTrue();
        var off = await users.SaveUserAsync(new UserForm(null, "antigo", "Desativado", UserRole.Administrator, null, false), "Antigo2026", "Antigo2026");
        off.IsSuccess.ShouldBeTrue(off.ErrorMessage);

        var authorizer = new CodeControl.Runtime.Ipc.PipeAuthorizer(env.Get<IUserRepository>(), env.Get<IUserGroupRepository>(), TimeProvider.System);
        RuntimeRequest Req(RuntimeCommand command, string? user) => new(RuntimeProtocol.Version, 1, command, user);

        (await authorizer.CheckAsync(Req(RuntimeCommand.Poll, null), default)).ShouldBeNull();
        (await authorizer.CheckAsync(Req(RuntimeCommand.Start, "admin"), default)).ShouldBeNull();
        (await authorizer.CheckAsync(Req(RuntimeCommand.Start, null), default)).ShouldNotBeNull();
        (await authorizer.CheckAsync(Req(RuntimeCommand.Start, "visual"), default))!.ShouldContain("não tem a permissão");
        (await authorizer.CheckAsync(Req(RuntimeCommand.Write, "antigo"), default))!.ShouldContain("desativado");
        (await authorizer.CheckAsync(Req(RuntimeCommand.Stop, "fantasma"), default)).ShouldNotBeNull();
        var ack = new RuntimeRequest(RuntimeProtocol.Version, 2, RuntimeCommand.Alarms, "visual", Alarms: new AlarmRequest(AlarmOperation.Acknowledge));
        (await authorizer.CheckAsync(ack, default)).ShouldNotBeNull();
        var summary = new RuntimeRequest(RuntimeProtocol.Version, 3, RuntimeCommand.Alarms, "visual", Alarms: new AlarmRequest(AlarmOperation.Summary));
        (await authorizer.CheckAsync(summary, default)).ShouldBeNull();
    }
}
