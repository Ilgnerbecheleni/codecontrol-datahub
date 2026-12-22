using CodeControl.Contracts.Ipc;
using CodeControl.Core.Licensing;

namespace CodeControl.Infrastructure.Ipc;

/// <summary>Licença no modo serviço: a interface só pergunta; quem confere a assinatura e grava é o serviço.</summary>
public sealed class PipeLicenseProvider(PipeRuntimeClient client) : ILicenseProvider
{
    public async Task<LicenseStatus> GetStatusAsync(CancellationToken ct = default) =>
        (await client.SendLicenseAsync(new LicenseRequest(LicenseOperation.Status), ct).ConfigureAwait(false)).Status;

    public async Task<LicenseActivationResult> ActivateAsync(string licenseText, string user, CancellationToken ct = default)
    {
        var response = await client.SendLicenseAsync(new LicenseRequest(LicenseOperation.Activate, licenseText), ct).ConfigureAwait(false);
        return new LicenseActivationResult(response.Activated == true, response.Message ?? string.Empty, response.Status);
    }
}
