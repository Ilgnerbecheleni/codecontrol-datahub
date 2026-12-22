using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeControl.Core.Common;

namespace CodeControl.Core.Api;

/// <summary>
/// API REST local de leitura (etapa 10). Desligada por padrão; só aceita pedidos com o token de acesso.
/// O token nunca é guardado: só o hash SHA-256 (o token tem 256 bits aleatórios, então um hash rápido basta;
/// senhas de usuário continuam com PBKDF2).
/// </summary>
public sealed record RestApiSettings
{
    public const string SettingsKey = "api.rest";
    public const int DefaultPort = 8095;
    public const string TokenPrefix = "ccdh_";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool Enabled { get; init; }

    public int Port { get; init; } = DefaultPort;

    /// <summary>false = só este computador (127.0.0.1). true = toda a rede (todas as interfaces).</summary>
    public bool AllowRemote { get; init; }

    public string? TokenHash { get; init; }

    /// <summary>Últimos 4 caracteres do token, para o usuário reconhecer qual está em uso.</summary>
    public string? TokenHint { get; init; }

    public DateTimeOffset? TokenCreatedAt { get; init; }

    public bool HasToken => !string.IsNullOrEmpty(TokenHash);

    public static RestApiSettings Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new RestApiSettings() : JsonSerializer.Deserialize<RestApiSettings>(json, Json) ?? new RestApiSettings();

    public string Write() => JsonSerializer.Serialize(this, Json);

    public IEnumerable<Error> Validate()
    {
        if (Port is < 1024 or > 65535)
        {
            yield return Error.Validation(nameof(Port), "A porta da API deve estar entre 1024 e 65535.");
        }

        if (Enabled && !HasToken)
        {
            yield return Error.Validation(nameof(TokenHash), "Gere um token de acesso antes de ligar a API.");
        }
    }

    public static string GenerateToken() => TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Compara em tempo constante (não revela, pelo tempo de resposta, quantos caracteres conferem).</summary>
    public bool Accepts(string? token)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(TokenHash) || token.Length > 200)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(token)), Encoding.ASCII.GetBytes(TokenHash));
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
