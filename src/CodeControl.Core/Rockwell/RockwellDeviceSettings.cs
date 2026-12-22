using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Common;

namespace CodeControl.Core.Rockwell;

/// <summary>Família do CLP Rockwell/Allen-Bradley. Define o tipo de CLP que a libplctag usa no EtherNet/IP.</summary>
public enum RockwellPlcFamily
{
    /// <summary>ControlLogix (1756). Exige o caminho até a CPU no rack (ex.: 1,0 = backplane, slot 0).</summary>
    ControlLogix,

    /// <summary>CompactLogix (1769/5069). Usa o mesmo protocolo do ControlLogix; o caminho costuma ser 1,0.</summary>
    CompactLogix,

    /// <summary>Micro800 (Micro820/850/870). Não usa caminho; só tags globais.</summary>
    Micro800,
}

/// <summary>
/// Configuração de comunicação EtherNet/IP (CIP) com CLPs Rockwell, guardada em <c>Device.ConnectionSettingsJson</c>.
/// </summary>
public sealed record RockwellDeviceSettings
{
    public const int DefaultPort = 44818;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public string Host { get; init; } = "192.168.0.20";

    public int Port { get; init; } = DefaultPort;

    public RockwellPlcFamily Family { get; init; } = RockwellPlcFamily.CompactLogix;

    /// <summary>Caminho CIP até a CPU (porta,endereço...). Ex.: <c>1,0</c> = backplane, slot 0. Ignorado no Micro800.</summary>
    public string Path { get; init; } = "1,0";

    /// <summary>Usa mensagens conectadas (Forward Open). Recomendado; desligue só se o CLP recusar conexões.</summary>
    public bool UseConnectedMessaging { get; init; } = true;

    public bool RequiresPath => Family is RockwellPlcFamily.ControlLogix or RockwellPlcFamily.CompactLogix;

    public static RockwellDeviceSettings Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new RockwellDeviceSettings();
        }

        return JsonSerializer.Deserialize<RockwellDeviceSettings>(json, Json) ?? new RockwellDeviceSettings();
    }

    public string Write() => JsonSerializer.Serialize(this, Json);

    public static string FamilyName(RockwellPlcFamily family) => family switch
    {
        RockwellPlcFamily.ControlLogix => "ControlLogix",
        RockwellPlcFamily.CompactLogix => "CompactLogix",
        RockwellPlcFamily.Micro800 => "Micro800",
        _ => family.ToString(),
    };

    /// <summary>Texto curto para telas (ex.: <c>CompactLogix · 192.168.0.20 · caminho 1,0</c>).</summary>
    public string Describe()
    {
        var endpoint = Port == DefaultPort ? Host : $"{Host}:{Port}";
        return RequiresPath ? $"{FamilyName(Family)} · {endpoint} · caminho {Path}" : $"{FamilyName(Family)} · {endpoint}";
    }

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host.Any(c => char.IsWhiteSpace(c) || c is ':' or '&' or '='))
        {
            yield return Error.Validation("Rockwell.Host", "Informe o IP ou nome do CLP (sem espaços).");
        }

        if (Port is < 1 or > 65535)
        {
            yield return Error.Validation("Rockwell.Port", "A porta TCP deve estar entre 1 e 65535 (EtherNet/IP usa 44818).");
        }

        if (!Enum.IsDefined(Family))
        {
            yield return Error.Validation("Rockwell.Family", "Família de CLP inválida.");
        }

        if (RequiresPath && !IsValidPath(Path))
        {
            yield return Error.Validation("Rockwell.Path", "Informe o caminho até a CPU com números separados por vírgula (ex.: 1,0 para o slot 0).");
        }
    }

    /// <summary>Caminho CIP: números 0..255 separados por vírgula, no máximo 16 elementos.</summary>
    public static bool IsValidPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var parts = path.Split(',');
        return parts.Length is >= 1 and <= 16 && parts.All(p => int.TryParse(p.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 255);
    }
}
