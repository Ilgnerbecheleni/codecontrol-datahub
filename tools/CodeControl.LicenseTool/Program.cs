using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CodeControl.Core.Licensing;
using CodeControl.Infrastructure.Licensing;

// Emissão de licenças do CodeControl DataHub. Uso:
//   keygen  --private <arquivo.pem> [--update-source <LicensePublicKey.cs>]
//   issue   --private <arquivo.pem> --machine <código> --customer "<cliente>" --edition <free|starter|professional|enterprise>
//           [--expires aaaa-mm-dd] [--max-variables N] [--max-devices N] [--feature <nome>]... [--id <id>] [--out <arquivo.cclic>]
//   verify  --license <arquivo.cclic> [--public <base64>]
//   machine (mostra o código desta máquina)
return Run(args);

static int Run(string[] args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        Console.WriteLine("Comandos: keygen, issue, verify, machine. Veja o cabeçalho de Program.cs ou docs/Licensing.md.");
        return args.Length == 0 ? 1 : 0;
    }

    var options = Parse(args.Skip(1).ToArray());
    try
    {
        return args[0] switch
        {
            "keygen" => KeyGen(options),
            "issue" => Issue(options),
            "verify" => Verify(options),
            "machine" => Print(MachineCode.Current()),
            _ => Fail($"Comando desconhecido: {args[0]}"),
        };
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException or FormatException or KeyNotFoundException)
    {
        return Fail(ex.Message);
    }
}

static int KeyGen(Dictionary<string, List<string>> o)
{
    var privatePath = One(o, "private");
    if (File.Exists(privatePath))
    {
        return Fail($"{privatePath} já existe. Não sobrescrevo uma chave privada: licenças emitidas com ela deixariam de ser reconhecidas.");
    }

    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    File.WriteAllText(privatePath, key.ExportECPrivateKeyPem());
    var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    Console.WriteLine($"Chave privada gravada em {Path.GetFullPath(privatePath)}. Guarde em local seguro e faça cópia: sem ela não dá para emitir licenças.");
    Console.WriteLine("Chave pública: " + publicKey);
    if (Opt(o, "update-source") is { } source)
    {
        var text = File.ReadAllText(source);
        var updated = Regex.Replace(text, "public const string Value = \"[^\"]*\";", $"public const string Value = \"{publicKey}\";");
        File.WriteAllText(source, updated);
        Console.WriteLine($"{source} atualizado. Recompile o produto para reconhecer licenças desta chave.");
    }

    return 0;
}

static int Issue(Dictionary<string, List<string>> o)
{
    using var key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(One(o, "private")));
    var edition = Enum.Parse<LicenseEdition>(One(o, "edition"), ignoreCase: true);
    if (edition is LicenseEdition.Trial or LicenseEdition.Development)
    {
        return Fail("Avaliação e desenvolvimento não são emitidos: o produto calcula sozinho.");
    }

    var license = new LicenseDocument
    {
        LicenseId = Opt(o, "id") ?? $"CCDH-{DateTime.UtcNow:yyyyMMdd}-{RandomNumberGenerator.GetHexString(6)}",
        Customer = One(o, "customer"),
        Edition = edition,
        MachineCode = One(o, "machine").Trim().ToUpperInvariant(),
        IssuedAt = DateTimeOffset.UtcNow,
        ExpiresAt = Opt(o, "expires") is { } exp ? DateTimeOffset.ParseExact(exp, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal).AddDays(1) : null,
        MaxVariables = Opt(o, "max-variables") is { } mv ? int.Parse(mv, CultureInfo.InvariantCulture) : null,
        MaxDevices = Opt(o, "max-devices") is { } md ? int.Parse(md, CultureInfo.InvariantCulture) : null,
        ExtraFeatures = [.. (o.GetValueOrDefault("feature") ?? []).Select(f => Enum.Parse<LicenseFeature>(f, ignoreCase: true))],
    };
    var text = LicenseCodec.Encode(license, key);
    var limits = LicenseEditions.Of(license);
    var header = $"# {license.Edition.DisplayName()} · {license.Customer} · máquina {license.MachineCode} · id {license.LicenseId}";
    if (Opt(o, "out") is { } output)
    {
        File.WriteAllText(output, header + Environment.NewLine + text + Environment.NewLine);
        Console.WriteLine($"Licença gravada em {Path.GetFullPath(output)}.");
    }
    else
    {
        Console.WriteLine(text);
    }

    Console.Error.WriteLine($"{header} · variáveis {limits.MaxVariables?.ToString(CultureInfo.InvariantCulture) ?? "sem limite"} · dispositivos {limits.MaxDevices?.ToString(CultureInfo.InvariantCulture) ?? "sem limite"} · válida até {license.ExpiresAt?.AddSeconds(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "sem prazo"}");
    return 0;
}

static int Verify(Dictionary<string, List<string>> o)
{
    using var key = LicenseCodec.ImportPublicKey(Opt(o, "public") ?? LicensePublicKey.Value);
    var license = LicenseCodec.Decode(File.ReadAllText(One(o, "license")), key, out var error);
    if (license is null)
    {
        return Fail(error);
    }

    Console.WriteLine($"Válida: {license.Edition.DisplayName()} · {license.Customer} · máquina {license.MachineCode} · válida até {license.ExpiresAt?.AddSeconds(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "sem prazo"}");
    return 0;
}

static int Print(string text)
{
    Console.WriteLine(text);
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine("Erro: " + message);
    return 2;
}

static Dictionary<string, List<string>> Parse(string[] args)
{
    var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
        {
            throw new ArgumentException($"Argumento inválido: {args[i]}");
        }

        var name = args[i][2..];
        if (!result.TryGetValue(name, out var list))
        {
            result[name] = list = [];
        }

        list.Add(args[++i]);
    }

    return result;
}

static string One(Dictionary<string, List<string>> o, string name) =>
    Opt(o, name) ?? throw new ArgumentException($"Informe --{name}.");

static string? Opt(Dictionary<string, List<string>> o, string name) => o.TryGetValue(name, out var v) ? v[^1] : null;
