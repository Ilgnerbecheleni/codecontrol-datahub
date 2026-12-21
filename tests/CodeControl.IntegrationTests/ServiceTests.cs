using CodeControl.Application.Devices;
using CodeControl.Application.Security;
using CodeControl.Application.Variables;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.IntegrationTests;

public sealed class AuthServiceTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;

    private AuthService Auth => _env.Get<AuthService>();

    public ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task FirstRun_RequiresSetup_ThenCreatesAdminOnce()
    {
        (await Auth.IsSetupRequiredAsync()).ShouldBeTrue();

        var created = await Auth.CreateInitialAdministratorAsync(new InitialAdminRequest("admin", "Maria Souza", "Industria2026", "Industria2026"));

        created.IsSuccess.ShouldBeTrue(created.ErrorMessage);
        created.Value.Role.ShouldBe(UserRole.Administrator);
        _env.Get<IUserSession>().Current!.UserName.ShouldBe("admin");
        (await Auth.IsSetupRequiredAsync()).ShouldBeFalse();

        var second = await Auth.CreateInitialAdministratorAsync(new InitialAdminRequest("outro", "Outro", "Industria2026", "Industria2026"));
        second.IsFailure.ShouldBeTrue();
        second.Errors[0].Kind.ShouldBe(ErrorKind.Conflict);
    }

    [Fact]
    public async Task CreateAdmin_RejectsWeakPassword()
    {
        var result = await Auth.CreateInitialAdministratorAsync(new InitialAdminRequest("admin", "Maria", "123", "123"));
        result.IsFailure.ShouldBeTrue();
        (await Auth.IsSetupRequiredAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task Login_SucceedsWithRightPassword_IgnoringUserNameCase_AndLogsAccess()
    {
        await _env.SignInAdminAsync();
        await Auth.LogoutAsync();

        (await Auth.LoginAsync("ADMIN", "Industria2026")).IsSuccess.ShouldBeTrue();
        (await Auth.LoginAsync("admin", "errada123")).IsFailure.ShouldBeTrue();
        (await Auth.LoginAsync("ninguem", "Industria2026")).Errors[0].Message.ShouldBe("Usuário ou senha inválidos.");

        var log = await _env.Get<IAccessLogRepository>().ListRecentAsync(10);
        log.Count(e => e.Success).ShouldBe(1);
        log.Count(e => !e.Success).ShouldBe(2);
    }

    [Fact]
    public async Task FiveWrongPasswords_LockTheUser_EvenWithTheRightPasswordAfterwards()
    {
        await _env.SignInAdminAsync();
        for (var i = 0; i < AuthService.MaxFailedAttempts; i++)
        {
            await Auth.LoginAsync("admin", "errada123");
        }

        var locked = await Auth.LoginAsync("admin", "Industria2026");
        locked.IsFailure.ShouldBeTrue();
        locked.Errors[0].Message.ShouldContain("bloqueado");
    }
}

public sealed class CatalogServiceTests : IAsyncLifetime
{
    private TestEnvironment _env = null!;

    private DeviceService Devices => _env.Get<DeviceService>();

    private VariableService Variables => _env.Get<VariableService>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task DeviceName_MustBeUnique_IgnoringCase()
    {
        (await Devices.CreateAsync(TestEnvironment.SimulatedDevice("Forno 01"))).IsSuccess.ShouldBeTrue();
        var duplicate = await Devices.CreateAsync(TestEnvironment.SimulatedDevice("  forno 01 "));
        duplicate.IsFailure.ShouldBeTrue();
        duplicate.Errors[0].Kind.ShouldBe(ErrorKind.Conflict);
    }

    [Fact]
    public async Task VariableCrud_ValidatesAndPersists()
    {
        var device = (await Devices.CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        var created = await Variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "Temperatura"));
        created.IsSuccess.ShouldBeTrue(created.ErrorMessage);

        (await Variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "TEMPERATURA"))).IsFailure.ShouldBeTrue();

        var edited = created.Value;
        edited.Name = "Temperatura zona 1";
        edited.Decimals = 1;
        (await Variables.UpdateAsync(edited)).IsSuccess.ShouldBeTrue();
        (await Variables.GetAsync(edited.Id))!.Name.ShouldBe("Temperatura zona 1");

        var copy = await Variables.DuplicateAsync(edited.Id);
        copy.Value.Name.ShouldBe("Temperatura zona 1_copia");

        (await Variables.DeleteAsync(edited.Id)).IsSuccess.ShouldBeTrue();
        (await Variables.ListByDeviceAsync(device.Id)).Select(v => v.Name).ShouldBe(["Temperatura zona 1_copia"]);
    }

    [Fact]
    public async Task DuplicateDevice_CopiesVariables_AndStartsDisabled()
    {
        var device = (await Devices.CreateAsync(TestEnvironment.SimulatedDevice())).Value;
        await Variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "A"));
        await Variables.CreateAsync(TestEnvironment.SimulatedVariable(device.Id, "B"));

        var copy = (await Devices.DuplicateAsync(device.Id)).Value;

        copy.Name.ShouldBe("Forno 01 (cópia)");
        copy.Enabled.ShouldBeFalse();
        (await Variables.ListByDeviceAsync(copy.Id)).Select(v => v.Name).ShouldBe(["A", "B"]);
        (await Devices.GetDeletionImpactAsync(copy.Id)).Value.VariableCount.ShouldBe(2);
    }

    [Fact]
    public async Task Viewer_CannotChangeTheCatalog()
    {
        var session = _env.Get<IUserSession>();
        session.SignIn(new AuthenticatedUser(Guid.NewGuid(), "leitor", "Leitor", UserRole.Viewer));

        var result = await Devices.CreateAsync(TestEnvironment.SimulatedDevice());

        result.IsFailure.ShouldBeTrue();
        result.Errors[0].Kind.ShouldBe(ErrorKind.Forbidden);
        (await Devices.ListAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutSession_ChangesAreRejected()
    {
        await _env.Get<AuthService>().LogoutAsync();
        (await Devices.CreateAsync(TestEnvironment.SimulatedDevice())).Errors[0].Kind.ShouldBe(ErrorKind.Unauthorized);
    }
}
