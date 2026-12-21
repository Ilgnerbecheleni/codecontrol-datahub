using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Users;
using CodeControl.Core.Variables;

namespace CodeControl.UnitTests;

public class DeviceValidatorTests
{
    [Fact]
    public void ValidDevice_HasNoErrors() =>
        DeviceValidator.Validate(new Device { Name = "Forno 01" }).ShouldBeEmpty();

    [Fact]
    public void MissingName_AndBadIntervals_AreReportedTogether()
    {
        var errors = DeviceValidator.Validate(new Device { Name = " ", PollingIntervalMs = 10, TimeoutMs = 1 }).ToList();
        errors.Select(e => e.Field).ShouldBe(["Name", "PollingIntervalMs", "TimeoutMs"], ignoreOrder: true);
    }
}

public class VariableValidatorTests
{
    private static Variable Valid() => new() { DeviceId = Guid.NewGuid(), Name = "Temperatura", DataType = DataType.Float32 };

    [Fact]
    public void ValidVariable_HasNoErrors() =>
        VariableValidator.Validate(Valid(), ProtocolType.Simulator).ShouldBeEmpty();

    [Fact]
    public void MinGreaterThanMax_IsInvalid()
    {
        var v = Valid();
        v.MinValue = 10;
        v.MaxValue = 5;
        VariableValidator.Validate(v, ProtocolType.Simulator).ShouldContain(e => e.Field == "MinValue");
    }

    [Fact]
    public void Scaling_OnNonNumericType_IsInvalid()
    {
        var v = Valid();
        v.DataType = DataType.Boolean;
        v.ScalingMode = ScalingMode.FactorOffset;
        VariableValidator.Validate(v, ProtocolType.Simulator).ShouldContain(e => e.Field == "ScalingMode");
    }

    [Fact]
    public void LinearScaling_WithEqualRanges_IsInvalid()
    {
        var v = Valid();
        v.ScalingMode = ScalingMode.Linear;
        v.RawMin = v.RawMax = 10;
        v.EngineeringMin = v.EngineeringMax = 1;
        var fields = VariableValidator.Validate(v, ProtocolType.Simulator).Select(e => e.Field).ToList();
        fields.ShouldContain("RawMax");
        fields.ShouldContain("EngineeringMax");
    }

    [Fact]
    public void RealProtocol_RequiresAddress() =>
        VariableValidator.Validate(Valid(), ProtocolType.ModbusTcp).ShouldContain(e => e.Field == "Address");

    [Fact]
    public void SimulatorSettings_AreValidated()
    {
        var v = Valid();
        v.Simulation = new SimulatorSignalSettings(Minimum: 10, Maximum: 0, PeriodSeconds: 0, FailureRatePercent: 150);
        VariableValidator.Validate(v, ProtocolType.Simulator).Count().ShouldBe(3);
    }

    [Fact]
    public void Clone_NeverInheritsWritePermission()
    {
        var v = Valid();
        v.AllowWrite = true;
        var copy = v.CloneAsNew("Copia");
        copy.AllowWrite.ShouldBeFalse();
        copy.Id.ShouldNotBe(v.Id);
    }
}

public class UserRulesTests
{
    [Theory]
    [InlineData("curta1", "curta1")]
    [InlineData("somenteletras", "somenteletras")]
    [InlineData("12345678", "12345678")]
    [InlineData("Senha123", "Outra123")]
    public void WeakOrMismatchedPassword_IsRejected(string password, string confirmation) =>
        UserValidator.ValidatePassword(password, confirmation).ShouldNotBeEmpty();

    [Fact]
    public void GoodPassword_IsAccepted() =>
        UserValidator.ValidatePassword("Industria2026", "Industria2026").ShouldBeEmpty();

    [Theory]
    [InlineData("ab")]
    [InlineData("nome com espaço")]
    public void InvalidUserName_IsRejected(string userName) =>
        UserValidator.ValidateUserName(userName).ShouldNotBeEmpty();

    [Fact]
    public void Roles_HaveExpectedPermissions()
    {
        RolePermissions.Has(UserRole.Administrator, Permission.ManageUsers).ShouldBeTrue();
        RolePermissions.Has(UserRole.Engineer, Permission.ManageDevices).ShouldBeTrue();
        RolePermissions.Has(UserRole.Engineer, Permission.ManageUsers).ShouldBeFalse();
        RolePermissions.Has(UserRole.Operator, Permission.ManageVariables).ShouldBeFalse();
        RolePermissions.Has(UserRole.Viewer, Permission.ControlAcquisition).ShouldBeFalse();
        RolePermissions.Has(UserRole.Viewer, Permission.ViewData).ShouldBeTrue();
    }
}
