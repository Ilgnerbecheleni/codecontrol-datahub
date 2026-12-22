using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Licensing;

namespace CodeControl.Infrastructure.Licensing;

/// <summary>
/// Formato da chave de ativação: <c>CCDH-LIC-1.&lt;conteúdo&gt;.&lt;assinatura&gt;</c>, os dois em Base64 URL.
/// A assinatura é ECDSA P-256 com SHA-256 sobre <c>CCDH-LIC-1.&lt;conteúdo&gt;</c> (como um JWT ES256).
/// O produto só tem a chave pública: dá para conferir, não para emitir.
/// </summary>
public static class LicenseCodec
{
    public const string Prefix = "CCDH-LIC-1.";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Assina (só na ferramenta de emissão, que tem a chave privada).</summary>
    public static string Encode(LicenseDocument license, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(license, Json));
        var signed = Prefix + payload;
        var signature = privateKey.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signed + "." + Base64Url(signature);
    }

    /// <summary>Confere a assinatura e devolve o conteúdo; null com a mensagem do motivo se não for válida.</summary>
    public static LicenseDocument? Decode(string? text, ECDsa publicKey, out string error)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        var key = Normalize(text);
        if (!key.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = "Isto não é uma chave de licença do CodeControl DataHub (deve começar com CCDH-LIC-1.).";
            return null;
        }

        var parts = key[Prefix.Length..].Split('.');
        if (parts.Length != 2)
        {
            error = "Chave de licença incompleta. Copie o texto inteiro, sem cortar.";
            return null;
        }

        byte[] payload;
        byte[] signature;
        try
        {
            payload = FromBase64Url(parts[0]);
            signature = FromBase64Url(parts[1]);
        }
        catch (FormatException)
        {
            error = "Chave de licença com caracteres inválidos.";
            return null;
        }

        if (!publicKey.VerifyData(Encoding.ASCII.GetBytes(Prefix + parts[0]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        {
            error = "Assinatura inválida: a licença foi alterada ou não foi emitida para este produto.";
            return null;
        }

        try
        {
            var license = JsonSerializer.Deserialize<LicenseDocument>(payload, Json);
            if (license is null || license.Format != LicenseDocument.CurrentFormat)
            {
                error = "Formato de licença não suportado por esta versão.";
                return null;
            }

            error = string.Empty;
            return license;
        }
        catch (JsonException)
        {
            error = "Conteúdo da licença ilegível.";
            return null;
        }
    }

    /// <summary>Tira espaços, quebras de linha e linhas de comentário (arquivo .cclic pode ter cabeçalho).</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));
        return string.Concat(lines.SelectMany(l => l.Where(c => !char.IsWhiteSpace(c))));
    }

    public static ECDsa ImportPublicKey(string base64SubjectPublicKeyInfo)
    {
        var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(base64SubjectPublicKeyInfo), out _);
        return key;
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }
}
