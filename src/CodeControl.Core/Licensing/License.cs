namespace CodeControl.Core.Licensing;

// Licenciamento comercial (seção 30). Os limites das edições são provisórios e ficam todos aqui.
// Em TypeScript seria um "plans.ts" com os planos e um verificador de JWT: a licença é um JSON assinado e o
// produto só conhece a chave pública (quem tem a privada é quem emite licenças, fora do executável).

public enum LicenseEdition
{
    Free,
    Starter,
    Professional,
    Enterprise,

    /// <summary>Avaliação: todos os recursos por um período a partir da primeira execução.</summary>
    Trial,

    /// <summary>Modo de desenvolvimento: tudo liberado, sem prazo (variável de ambiente ou compilação Debug).</summary>
    Development,
}

public enum LicenseFeature
{
    ExternalDatabases,
    Alarms,
    MqttRepublish,
    Reports,
    CalculatedVariables,
    AdvancedProtocols,
}

/// <summary>Limites efetivos. Nulo = sem limite.</summary>
/// <remarks>Lista (não conjunto) porque atravessa o pipe em JSON, e o System.Text.Json não cria IReadOnlySet.</remarks>
public sealed record LicenseLimits(int? MaxVariables, int? MaxDevices, IReadOnlyList<LicenseFeature> Features)
{
    public bool Has(LicenseFeature feature) => Features.Contains(feature);
}

/// <summary>Conteúdo assinado de uma licença (o que o emissor grava e o produto confere).</summary>
public sealed class LicenseDocument
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;

    public string LicenseId { get; set; } = string.Empty;

    public string Customer { get; set; } = string.Empty;

    public LicenseEdition Edition { get; set; } = LicenseEdition.Professional;

    /// <summary>Código da máquina (<see cref="MachineCode"/>) para a qual a licença foi emitida.</summary>
    public string MachineCode { get; set; } = string.Empty;

    public DateTimeOffset IssuedAt { get; set; }

    /// <summary>Nulo = perpétua.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Limites personalizados (Enterprise); nulo = os da edição.</summary>
    public int? MaxVariables { get; set; }

    public int? MaxDevices { get; set; }

    /// <summary>Recursos extras além dos da edição.</summary>
    public List<LicenseFeature> ExtraFeatures { get; set; } = [];
}

public static class LicenseEditions
{
    public const int TrialDays = 30;

    private static readonly LicenseFeature[] All = Enum.GetValues<LicenseFeature>();

    /// <summary>Limites padrão de cada edição (provisórios, seção 30).</summary>
    public static LicenseLimits Of(LicenseEdition edition) => edition switch
    {
        LicenseEdition.Free => new(10, 2, []),
        LicenseEdition.Starter => new(100, 10, [LicenseFeature.CalculatedVariables, LicenseFeature.Reports]),
        LicenseEdition.Professional => new(1000, null,
        [
            LicenseFeature.ExternalDatabases, LicenseFeature.Alarms, LicenseFeature.MqttRepublish, LicenseFeature.Reports, LicenseFeature.CalculatedVariables,
        ]),
        _ => new(null, null, All),
    };

    /// <summary>Limites de uma licença: os da edição, com os personalizados e os recursos extras por cima.</summary>
    public static LicenseLimits Of(LicenseDocument license)
    {
        ArgumentNullException.ThrowIfNull(license);
        var baseLimits = Of(license.Edition);
        var features = baseLimits.Features.Concat(license.ExtraFeatures).Distinct().ToList();
        return new(license.MaxVariables ?? baseLimits.MaxVariables, license.MaxDevices ?? baseLimits.MaxDevices, features);
    }

    public static string DisplayName(this LicenseEdition edition) => edition switch
    {
        LicenseEdition.Free => "FREE",
        LicenseEdition.Starter => "STARTER",
        LicenseEdition.Professional => "PROFESSIONAL",
        LicenseEdition.Enterprise => "ENTERPRISE",
        LicenseEdition.Trial => "Avaliação",
        LicenseEdition.Development => "Desenvolvimento",
        _ => edition.ToString(),
    };

    public static string DisplayName(this LicenseFeature feature) => feature switch
    {
        LicenseFeature.ExternalDatabases => "Bancos externos (SQL Server, MySQL, MariaDB, PostgreSQL)",
        LicenseFeature.Alarms => "Alarmes e notificações por e-mail",
        LicenseFeature.MqttRepublish => "Republicação MQTT",
        LicenseFeature.Reports => "Relatórios programados",
        LicenseFeature.CalculatedVariables => "Variáveis calculadas",
        LicenseFeature.AdvancedProtocols => "Protocolos avançados (futuros)",
        _ => feature.ToString(),
    };
}

/// <summary>Situação da licença calculada pelo serviço (ou pelo motor integrado).</summary>
public sealed record LicenseStatus(
    LicenseEdition Edition,
    string MachineCode,
    LicenseLimits Limits,
    string? Customer,
    string? LicenseId,
    DateTimeOffset? ExpiresAt,
    bool Valid,
    string Message,
    int DevicesUsed,
    int VariablesUsed)
{
    public bool OverDeviceLimit => Limits.MaxDevices is { } max && DevicesUsed > max;

    public bool OverVariableLimit => Limits.MaxVariables is { } max && VariablesUsed > max;
}

/// <summary>Licença efetiva, consultada por quem aplica limites (motor) ou recusa cadastro (Application).</summary>
public interface ILicenseProvider
{
    Task<LicenseStatus> GetStatusAsync(CancellationToken ct = default);

    /// <summary>Valida e grava uma licença (texto da chave de ativação ou do arquivo). Falha não altera a licença atual.</summary>
    Task<LicenseActivationResult> ActivateAsync(string licenseText, string user, CancellationToken ct = default);
}

public sealed record LicenseActivationResult(bool Success, string Message, LicenseStatus Status);
