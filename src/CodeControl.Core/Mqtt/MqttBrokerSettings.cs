using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Common;

namespace CodeControl.Core.Mqtt;

/// <summary>Regra de acesso de um usuário do broker: um filtro de tópico e o que ele pode fazer nele.</summary>
public sealed record MqttTopicPermission(string Filter, bool CanPublish, bool CanSubscribe);

/// <summary>
/// Usuário do broker interno (não é usuário da interface). A senha fica só como hash PBKDF2,
/// como as senhas de login: o broker apenas confere, nunca precisa recuperá-la.
/// </summary>
public sealed record MqttBrokerUser
{
    public required string UserName { get; init; }

    public required string PasswordHash { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>Permissões por tópico. Lista vazia = nenhum acesso.</summary>
    public IReadOnlyList<MqttTopicPermission> Permissions { get; init; } = [new("#", true, true)];

    public bool CanPublish(string topic) => Permissions.Any(p => p.CanPublish && MqttTopic.Matches(p.Filter, topic));

    public bool CanSubscribe(string filter) => Permissions.Any(p => p.CanSubscribe && MqttTopic.IsCoveredBy(filter, p.Filter));
}

/// <summary>
/// Configuração do broker MQTT integrado (seção 11). Guardada em JSON na tabela Settings.
/// Padrões seguros: desligado, autenticação obrigatória, anônimo desabilitado e escuta só em 127.0.0.1;
/// expor em outras interfaces de rede é uma escolha explícita do administrador.
/// </summary>
public sealed record MqttBrokerSettings
{
    public const string SettingsKey = "mqtt.broker";
    public const string Loopback = "127.0.0.1";
    public const string AllInterfaces = "0.0.0.0";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public bool Enabled { get; init; }

    /// <summary>Endereço IPv4 de escuta: 127.0.0.1 (só este computador), um IP de uma interface ou 0.0.0.0 (todas).</summary>
    public string ListenAddress { get; init; } = Loopback;

    public int Port { get; init; } = 1883;

    public bool TlsEnabled { get; init; }

    public int TlsPort { get; init; } = 8883;

    /// <summary>Certificado do servidor (PFX/P12 com chave privada), fornecido pelo administrador. Nunca embutido no executável.</summary>
    public string? TlsCertificatePath { get; init; }

    /// <summary>Senha do PFX, protegida (DPAPI/AES-GCM).</summary>
    public string? ProtectedTlsCertificatePassword { get; init; }

    /// <summary>Com TLS ligado, desliga a porta sem criptografia.</summary>
    public bool DisablePlainPort { get; init; }

    public bool AllowAnonymous { get; init; }

    public int MaxConnections { get; init; } = 100;

    public int MaxPayloadBytes { get; init; } = 256 * 1024;

    public bool RetainEnabled { get; init; } = true;

    /// <summary>Sessões persistentes (em memória, enquanto o broker estiver ativo) para clientes com Clean Session = false.</summary>
    public bool PersistentSessions { get; init; } = true;

    public IReadOnlyList<MqttBrokerUser> Users { get; init; } = [];

    /// <summary>Permissões de quem conecta sem usuário, quando o anônimo é permitido. Padrão: só assinar.</summary>
    public IReadOnlyList<MqttTopicPermission> AnonymousPermissions { get; init; } = [new("#", false, true)];

    public bool ExposedToNetwork => ListenAddress != Loopback;

    public static MqttBrokerSettings Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new MqttBrokerSettings() : JsonSerializer.Deserialize<MqttBrokerSettings>(json, Json) ?? new MqttBrokerSettings();

    public string Write() => JsonSerializer.Serialize(this, Json);

    public MqttBrokerUser? FindUser(string? userName) =>
        string.IsNullOrEmpty(userName) ? null : Users.FirstOrDefault(u => string.Equals(u.UserName, userName, StringComparison.Ordinal));

    public IEnumerable<Error> Validate()
    {
        if (!IPAddress.TryParse(ListenAddress, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            yield return Error.Validation(nameof(ListenAddress), "Informe um endereço IPv4 de escuta (ex.: 127.0.0.1 ou 0.0.0.0).");
        }

        if (Port is < 1 or > 65535)
        {
            yield return Error.Validation(nameof(Port), "A porta deve estar entre 1 e 65535.");
        }

        if (TlsEnabled)
        {
            if (TlsPort is < 1 or > 65535 || TlsPort == Port)
            {
                yield return Error.Validation(nameof(TlsPort), "A porta TLS deve estar entre 1 e 65535 e ser diferente da porta sem TLS.");
            }

            if (string.IsNullOrWhiteSpace(TlsCertificatePath))
            {
                yield return Error.Validation(nameof(TlsCertificatePath), "Com TLS, informe o certificado do servidor (arquivo .pfx com chave privada).");
            }
        }
        else if (DisablePlainPort)
        {
            yield return Error.Validation(nameof(DisablePlainPort), "Só é possível desligar a porta sem TLS com o TLS habilitado.");
        }

        if (MaxConnections is < 1 or > 10_000)
        {
            yield return Error.Validation(nameof(MaxConnections), "O limite de conexões deve estar entre 1 e 10000.");
        }

        if (MaxPayloadBytes is < 1024 or > 64 * 1024 * 1024)
        {
            yield return Error.Validation(nameof(MaxPayloadBytes), "O limite de payload deve estar entre 1 KB e 64 MB.");
        }

        if (Enabled && !AllowAnonymous && !Users.Any(u => u.Enabled))
        {
            yield return Error.Validation(nameof(Users), "Cadastre pelo menos um usuário do broker: a autenticação é obrigatória.");
        }

        var duplicates = Users.GroupBy(u => u.UserName, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
        {
            yield return Error.Validation(nameof(Users), $"Usuário do broker repetido: {string.Join(", ", duplicates)}.");
        }

        foreach (var permission in Users.SelectMany(u => u.Permissions).Concat(AnonymousPermissions))
        {
            if (MqttTopic.ValidateFilter(permission.Filter) is { } error)
            {
                yield return Error.Validation(nameof(Users), $"Permissão \"{permission.Filter}\": {error}");
            }
        }
    }

    public static string? ValidateUserName(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return "Informe o nome do usuário do broker.";
        }

        if (userName.Length > 64 || userName.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return "O usuário do broker deve ter até 64 caracteres, sem espaços.";
        }

        return null;
    }
}
