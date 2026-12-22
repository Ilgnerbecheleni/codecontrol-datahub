using System.Globalization;
using System.Security.Cryptography;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Licensing;
using CodeControl.Infrastructure.Paths;

namespace CodeControl.Infrastructure.Licensing;

public sealed class LicenseOptions
{
    public const string ModeVariable = "CODECONTROL_LICENSE_MODE";

    /// <summary>Tudo liberado, sem prazo (compilação Debug ou <c>CODECONTROL_LICENSE_MODE=development</c>).</summary>
    public bool DevelopmentMode { get; set; }

    /// <summary>Chave pública que confere as licenças (Base64 SPKI). Padrão: <see cref="LicensePublicKey.Value"/>.</summary>
    public string PublicKey { get; set; } = LicensePublicKey.Value;

    /// <summary>Código desta máquina (os testes trocam). Padrão: <see cref="MachineCode.Current"/>.</summary>
    public Func<string> MachineCode { get; set; } = Licensing.MachineCode.Current;

    public static bool DevelopmentFromEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable(ModeVariable), "development", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Licença efetiva no host do motor (serviço do Windows ou modo integrado): é aqui que a assinatura é
/// conferida (seção 30, "centralizar validação no serviço"). Tudo local, sem internet: uma queda de rede nunca
/// muda a licença. Licença vencida ou inválida não apaga nada; só volta aos limites da avaliação ou FREE.
/// </summary>
public sealed class LicenseService : ILicenseProvider, IDisposable
{
    public const string TrialSettingKey = "license.trialStartedAt";
    public const string FileName = "license.cclic";
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(10);

    private readonly AppPaths _paths;
    private readonly ISettingsRepository _settings;
    private readonly IDeviceRepository _devices;
    private readonly IVariableRepository _variables;
    private readonly IAuditRepository _audit;
    private readonly LicenseOptions _options;
    private readonly TimeProvider _time;
    private readonly ECDsa _publicKey;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, LicenseStatus Status)? _cache;

    public LicenseService(AppPaths paths, ISettingsRepository settings, IDeviceRepository devices, IVariableRepository variables, IAuditRepository audit, LicenseOptions options, TimeProvider time)
    {
        _paths = paths;
        _settings = settings;
        _devices = devices;
        _variables = variables;
        _audit = audit;
        _options = options;
        _time = time;
        _publicKey = LicenseCodec.ImportPublicKey(options.PublicKey);
    }

    public string LicensePath => Path.Combine(_paths.Config, FileName);

    public async Task<LicenseStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (_cache is { } c && now - c.At < CacheTime)
        {
            return c.Status;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var status = await ComputeAsync(File.Exists(LicensePath) ? await File.ReadAllTextAsync(LicensePath, ct).ConfigureAwait(false) : null, now, ct).ConfigureAwait(false);
            _cache = (now, status.Status);
            return status.Status;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LicenseActivationResult> ActivateAsync(string licenseText, string user, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, accepted, problem) = await ComputeAsync(licenseText, now, ct).ConfigureAwait(false);
            if (!accepted)
            {
                await _audit.AddAsync(new AuditEntry(now, user, "Ativar licença", "Licença", null, "Recusada: " + problem), ct).ConfigureAwait(false);
                _cache = null;
                var current = await ComputeAsync(File.Exists(LicensePath) ? await File.ReadAllTextAsync(LicensePath, ct).ConfigureAwait(false) : null, now, ct).ConfigureAwait(false);
                return new LicenseActivationResult(false, problem ?? "Licença recusada.", current.Status);
            }

            Directory.CreateDirectory(_paths.Config);
            var temp = LicensePath + ".novo";
            await File.WriteAllTextAsync(temp, "# Licença do CodeControl DataHub. Não edite: a assinatura deixa de valer." + Environment.NewLine + LicenseCodec.Normalize(licenseText) + Environment.NewLine, ct).ConfigureAwait(false);
            File.Move(temp, LicensePath, overwrite: true);
            _cache = (now, status);
            await _audit.AddAsync(new AuditEntry(now, user, "Ativar licença", "Licença", status.LicenseId, $"{status.Edition.DisplayName()} · {status.Customer}"), ct).ConfigureAwait(false);
            return new LicenseActivationResult(true, $"Licença {status.Edition.DisplayName()} ativada para {status.Customer}.", status);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Descarta a situação em cache (ex.: depois de mudar o cadastro ou nos testes).</summary>
    public void Invalidate() => _cache = null;

    public void Dispose()
    {
        _publicKey.Dispose();
        _gate.Dispose();
    }

    /// <summary>Situação com o texto de licença informado. accepted = a licença é válida para esta máquina agora.</summary>
    private async Task<(LicenseStatus Status, bool Accepted, string? Problem)> ComputeAsync(string? licenseText, DateTimeOffset now, CancellationToken ct)
    {
        var machine = _options.MachineCode();
        var devices = (await _devices.ListAsync(ct).ConfigureAwait(false)).Count(d => d.Enabled);
        var variables = (await _variables.ListAsync(ct).ConfigureAwait(false)).Count(v => v.Enabled);

        string? problem = null;
        if (!string.IsNullOrWhiteSpace(licenseText))
        {
            var license = LicenseCodec.Decode(licenseText, _publicKey, out var error);
            if (license is null)
            {
                problem = error;
            }
            else if (!MachineCode.SameMachine(license.MachineCode, machine))
            {
                problem = $"Esta licença é da máquina {license.MachineCode}; o código desta máquina é {machine}.";
            }
            else if (license.ExpiresAt is { } exp && exp <= now)
            {
                problem = $"Licença vencida em {exp.AddSeconds(-1).ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.GetCultureInfo("pt-BR"))}. Os dados continuam disponíveis; renove para voltar aos recursos da edição {license.Edition.DisplayName()}.";
            }
            else if (license.Edition is LicenseEdition.Trial or LicenseEdition.Development)
            {
                problem = "Edição não permitida em licença emitida.";
            }
            else
            {
                var until = license.ExpiresAt is { } e ? $" válida até {e.AddSeconds(-1).ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.GetCultureInfo("pt-BR"))}" : " (perpétua)";
                return (new LicenseStatus(license.Edition, machine, LicenseEditions.Of(license), license.Customer, license.LicenseId, license.ExpiresAt, true,
                    $"Licença {license.Edition.DisplayName()} para {license.Customer}{until}.", devices, variables), true, null);
            }
        }

        if (_options.DevelopmentMode)
        {
            return (new LicenseStatus(LicenseEdition.Development, machine, LicenseEditions.Of(LicenseEdition.Development), null, null, null, true,
                (problem is null ? string.Empty : problem + " ") + "Modo de desenvolvimento: todos os recursos liberados.", devices, variables), false, problem ?? "Nenhuma licença informada.");
        }

        // Sem licença válida: avaliação a partir da primeira execução; depois, FREE.
        var trialStart = await TrialStartAsync(now, ct).ConfigureAwait(false);
        var trialEnd = trialStart.AddDays(LicenseEditions.TrialDays);
        var prefix = problem is null ? string.Empty : problem + " ";
        if (now < trialEnd)
        {
            var days = Math.Max(1, (int)Math.Ceiling((trialEnd - now).TotalDays));
            return (new LicenseStatus(LicenseEdition.Trial, machine, LicenseEditions.Of(LicenseEdition.Trial), null, null, trialEnd, problem is null,
                prefix + $"Avaliação com todos os recursos: {days} dia(s) restante(s).", devices, variables), false, problem);
        }

        return (new LicenseStatus(LicenseEdition.Free, machine, LicenseEditions.Of(LicenseEdition.Free), null, null, null, problem is null,
            prefix + "Avaliação encerrada: edição FREE. Ative uma licença para liberar mais variáveis e recursos.", devices, variables), false, problem);
    }

    private async Task<DateTimeOffset> TrialStartAsync(DateTimeOffset now, CancellationToken ct)
    {
        var stored = await _settings.GetAsync(TrialSettingKey, ct).ConfigureAwait(false);
        if (DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var start) && start <= now)
        {
            return start;
        }

        await _settings.SetAsync(TrialSettingKey, now.ToString("O", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        return now;
    }
}
