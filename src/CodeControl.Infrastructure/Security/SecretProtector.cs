using System.Security.Cryptography;
using System.Text;
using CodeControl.Core.Abstractions;

namespace CodeControl.Infrastructure.Security;

/// <summary>
/// Protege segredos que precisam ser recuperados (senha de broker externo, senha de PFX).
/// <list type="bullet">
/// <item>Windows: DPAPI com escopo de <b>máquina</b> (<see cref="DataProtectionScope.LocalMachine"/>), para que o
/// serviço (conta de sistema) abra o que a interface (usuário) gravou. O valor só abre neste computador:
/// copiar o config.db para outra máquina não revela as senhas.</item>
/// <item>Outros sistemas (testes e desenvolvimento): AES-256-GCM com chave aleatória num arquivo da pasta de
/// configuração, criado com permissão só para o dono.</item>
/// </list>
/// Formato: <c>dpapi:&lt;base64&gt;</c> ou <c>aesgcm:&lt;base64(nonce|tag|cifra)&gt;</c>. Nunca há chave no executável.
/// </summary>
public sealed class SecretProtector : ISecretProtector
{
    private const string DpapiPrefix = "dpapi:";
    private const string AesPrefix = "aesgcm:";

    // Entropia fixa: não é segredo, só separa os dados deste produto de outros usuários do DPAPI na máquina.
    private static readonly byte[] Entropy = "CodeControl.DataHub.Secrets.v1"u8.ToArray();

    private readonly string _keyFile;
    private readonly bool _useDpapi;
    private readonly Lock _keyLock = new();
    private byte[]? _key;

    public SecretProtector(string configDirectory, bool? useDpapi = null)
    {
        _keyFile = Path.Combine(configDirectory, "secrets.key");
        _useDpapi = useDpapi ?? OperatingSystem.IsWindows();
    }

    public string Protect(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            if (_useDpapi && OperatingSystem.IsWindows())
            {
                return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine));
            }

            var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
            var tag = new byte[AesGcm.TagByteSizes.MaxSize];
            var cipher = new byte[plain.Length];
            using (var aes = new AesGcm(GetKey(), tag.Length))
            {
                aes.Encrypt(nonce, plain, cipher, tag);
            }

            return AesPrefix + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public string Unprotect(string protectedSecret)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        try
        {
            if (protectedSecret.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new CryptographicException("Senha protegida com DPAPI só pode ser aberta no Windows.");
                }

                var data = Convert.FromBase64String(protectedSecret[DpapiPrefix.Length..]);
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine));
            }

            if (protectedSecret.StartsWith(AesPrefix, StringComparison.Ordinal))
            {
                var data = Convert.FromBase64String(protectedSecret[AesPrefix.Length..]);
                var nonceSize = AesGcm.NonceByteSizes.MaxSize;
                var tagSize = AesGcm.TagByteSizes.MaxSize;
                if (data.Length < nonceSize + tagSize)
                {
                    throw new CryptographicException("Segredo protegido corrompido.");
                }

                var plain = new byte[data.Length - nonceSize - tagSize];
                using var aes = new AesGcm(GetKey(), tagSize);
                aes.Decrypt(data.AsSpan(0, nonceSize), data.AsSpan(nonceSize + tagSize), data.AsSpan(nonceSize, tagSize), plain);
                return Encoding.UTF8.GetString(plain);
            }
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Segredo protegido corrompido.", ex);
        }

        throw new CryptographicException("Formato de segredo protegido desconhecido.");
    }

    private byte[] GetKey()
    {
        lock (_keyLock)
        {
            if (_key is not null)
            {
                return _key;
            }

            if (File.Exists(_keyFile))
            {
                _key = File.ReadAllBytes(_keyFile);
                if (_key.Length != 32)
                {
                    throw new CryptographicException($"Arquivo de chave inválido: {_keyFile}.");
                }

                return _key;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_keyFile)!);
            var key = RandomNumberGenerator.GetBytes(32);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(_keyFile, options))
            {
                stream.Write(key);
            }

            _key = key;
            return key;
        }
    }
}
