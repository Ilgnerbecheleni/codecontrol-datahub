using CodeControl.Core.Common;
using CodeControl.Core.Licensing;

namespace CodeControl.Application.Licensing;

/// <summary>
/// Confere a licença antes de cadastrar (seção 30). A regra vale de novo no motor, que é quem manda; aqui é para
/// avisar na hora, com mensagem clara. Sem licença disponível (serviço fora do ar), não bloqueia o cadastro.
/// </summary>
public static class LicenseGuard
{
    public static async Task<Error?> FeatureAsync(ILicenseProvider? licenses, LicenseFeature feature, CancellationToken ct)
    {
        if (await StatusAsync(licenses, ct).ConfigureAwait(false) is not { } status || status.Limits.Has(feature))
        {
            return null;
        }

        return Error.Validation("license", $"A edição {status.Edition.DisplayName()} não inclui \"{feature.DisplayName()}\". Veja Sistema › Licenciamento.");
    }

    public static async Task<Error?> CapacityAsync(ILicenseProvider? licenses, int newDevices, int newVariables, CancellationToken ct)
    {
        if (await StatusAsync(licenses, ct).ConfigureAwait(false) is not { } status)
        {
            return null;
        }

        if (newDevices > 0 && status.Limits.MaxDevices is { } maxDevices && status.DevicesUsed + newDevices > maxDevices)
        {
            return Error.Validation("license", $"A edição {status.Edition.DisplayName()} permite até {maxDevices} dispositivo(s) ativo(s); já existem {status.DevicesUsed}. Veja Sistema › Licenciamento.");
        }

        if (newVariables > 0 && status.Limits.MaxVariables is { } maxVariables && status.VariablesUsed + newVariables > maxVariables)
        {
            return Error.Validation("license", $"A edição {status.Edition.DisplayName()} permite até {maxVariables} variável(is) ativa(s); já existem {status.VariablesUsed}. Veja Sistema › Licenciamento.");
        }

        return null;
    }

    private static async Task<LicenseStatus?> StatusAsync(ILicenseProvider? licenses, CancellationToken ct)
    {
        if (licenses is null)
        {
            return null;
        }

        try
        {
            return await licenses.GetStatusAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
