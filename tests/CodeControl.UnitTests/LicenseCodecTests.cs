using System.Security.Cryptography;
using CodeControl.Core.Licensing;
using CodeControl.Infrastructure.Licensing;
using Shouldly;

namespace CodeControl.UnitTests;

public sealed class LicenseCodecTests
{
    [Fact]
    public void SignedLicense_RoundTrips_AndAnyChangeBreaksTheSignature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var publicKey = LicenseCodec.ImportPublicKey(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        var text = LicenseCodec.Encode(new LicenseDocument { LicenseId = "X", Customer = "Cliente", Edition = LicenseEdition.Starter, MachineCode = "AAAA-BBBB-CCCC-DDDD" }, key);

        text.ShouldStartWith(LicenseCodec.Prefix);
        var decoded = LicenseCodec.Decode(text, publicKey, out var error).ShouldNotBeNull(error);
        decoded.Edition.ShouldBe(LicenseEdition.Starter);
        decoded.Customer.ShouldBe("Cliente");

        var flipped = text[..^3] + (text[^3] == 'A' ? 'B' : 'A') + text[^2..];
        LicenseCodec.Decode(flipped, publicKey, out _).ShouldBeNull();
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherPublic = LicenseCodec.ImportPublicKey(Convert.ToBase64String(otherKey.ExportSubjectPublicKeyInfo()));
        LicenseCodec.Decode(text, otherPublic, out var otherError).ShouldBeNull();
        otherError.ShouldContain("Assinatura");
        LicenseCodec.Decode("qualquer coisa", publicKey, out _).ShouldBeNull();
    }

    [Fact]
    public void LicenseStatus_CrossesThePipeAsJson()
    {
        var status = new LicenseStatus(LicenseEdition.Trial, "AAAA-BBBB-CCCC-DDDD", LicenseEditions.Of(LicenseEdition.Trial), null, null, DateTimeOffset.UtcNow, true, "ok", 3, 40);
        var json = System.Text.Json.JsonSerializer.Serialize(new CodeControl.Contracts.Ipc.LicenseResponse(status, true, "m"), CodeControl.Contracts.Ipc.RuntimeProtocol.Json);
        var back = System.Text.Json.JsonSerializer.Deserialize<CodeControl.Contracts.Ipc.LicenseResponse>(json, CodeControl.Contracts.Ipc.RuntimeProtocol.Json)!;
        back.Status.Limits.Features.Count.ShouldBe(Enum.GetValues<LicenseFeature>().Length);
        back.Status.Limits.Has(LicenseFeature.Alarms).ShouldBeTrue();
        back.Status.VariablesUsed.ShouldBe(40);
        back.Activated.ShouldBe(true);
    }

    [Fact]
    public void ShippedPublicKey_IsAValidP256Key()
    {
        using var key = LicenseCodec.ImportPublicKey(LicensePublicKey.Value);
        key.KeySize.ShouldBe(256);
    }

    [Fact]
    public void MachineCode_IsStableFormatted_AndComparedLoosely()
    {
        var code = MachineCode.FromIdentifier("4c4c4544-0042-3510-8051-b4c04f4e3732");
        code.ShouldMatch("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$");
        MachineCode.FromIdentifier("4C4C4544-0042-3510-8051-B4C04F4E3732").ShouldBe(code);
        MachineCode.SameMachine(code, code.Replace("-", "").ToLowerInvariant()).ShouldBeTrue();
        MachineCode.FromIdentifier("outra").ShouldNotBe(code);
    }

    [Fact]
    public void Editions_FollowTheProvisionalLimits_AndCustomLimitsOverride()
    {
        LicenseEditions.Of(LicenseEdition.Free).MaxVariables.ShouldBe(10);
        LicenseEditions.Of(LicenseEdition.Starter).MaxDevices.ShouldBe(10);
        LicenseEditions.Of(LicenseEdition.Professional).Has(LicenseFeature.ExternalDatabases).ShouldBeTrue();
        LicenseEditions.Of(LicenseEdition.Professional).Has(LicenseFeature.AdvancedProtocols).ShouldBeFalse();
        LicenseEditions.Of(LicenseEdition.Enterprise).MaxVariables.ShouldBeNull();
        var custom = LicenseEditions.Of(new LicenseDocument { Edition = LicenseEdition.Starter, MaxVariables = 250, ExtraFeatures = [LicenseFeature.Alarms] });
        custom.MaxVariables.ShouldBe(250);
        custom.Has(LicenseFeature.Alarms).ShouldBeTrue();
    }
}
