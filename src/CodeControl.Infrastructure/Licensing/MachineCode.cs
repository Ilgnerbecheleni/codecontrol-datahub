using System.Security.Cryptography;
using System.Text;

namespace CodeControl.Infrastructure.Licensing;

/// <summary>
/// Código da máquina para licença: hash do identificador do Windows (MachineGuid), em 16 caracteres
/// (XXXX-XXXX-XXXX-XXXX). Não muda com o nome do computador nem com a troca de usuário; a interface e o
/// serviço (LocalSystem) leem o mesmo valor. Reinstalar o Windows gera outro código.
/// </summary>
public static class MachineCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // sem I, O, 0, 1

    public static string Current() => FromIdentifier(ReadIdentifier());

    public static string FromIdentifier(string identifier)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("CodeControl.DataHub|" + identifier.Trim().ToUpperInvariant()));
        var sb = new StringBuilder(19);
        for (var i = 0; i < 16; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                sb.Append('-');
            }

            sb.Append(Alphabet[hash[i] % Alphabet.Length]);
        }

        return sb.ToString();
    }

    public static bool SameMachine(string? a, string? b) =>
        string.Equals(Clean(a), Clean(b), StringComparison.OrdinalIgnoreCase);

    private static string Clean(string? code) => new((code ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());

    private static string ReadIdentifier()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (key?.GetValue("MachineGuid") is string guid && guid.Length > 0)
            {
                return guid;
            }
        }

        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } id)
            {
                return id;
            }
        }

        return Environment.MachineName; // último recurso: muda se o computador for renomeado
    }
}
