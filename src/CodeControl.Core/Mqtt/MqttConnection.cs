using CodeControl.Core.Common;

namespace CodeControl.Core.Mqtt;

public enum MqttProtocolVersion
{
    V311,
    V500,
}

/// <summary>
/// Conexão com um broker MQTT externo (Mosquitto, EMQX, HiveMQ, broker privado ou em nuvem).
/// Uma conexão é compartilhada por todos os dispositivos e republicações que a usam: nunca uma por variável.
/// A senha fica protegida (<see cref="Abstractions.ISecretProtector"/>), nunca em texto puro.
/// </summary>
public sealed class MqttConnection
{
    public const int MaxNameLength = 100;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 1883;

    /// <summary>Client ID. Vazio = gerado a partir do nome da máquina (estável entre reinícios).</summary>
    public string? ClientId { get; set; }

    public string? UserName { get; set; }

    /// <summary>Senha protegida (DPAPI/AES-GCM). Nulo = sem senha. Nunca exportada nem registrada em log.</summary>
    public string? ProtectedPassword { get; set; }

    public bool UseTls { get; set; }

    /// <summary>Arquivo do certificado da autoridade (CA) que assina o certificado do broker (PEM ou CRT).</summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>Certificado do cliente (PFX/P12), quando o broker exige autenticação mútua.</summary>
    public string? ClientCertificatePath { get; set; }

    /// <summary>Senha do arquivo PFX, protegida como a senha do usuário.</summary>
    public string? ProtectedClientCertificatePassword { get; set; }

    /// <summary>Aceita certificado do broker sem cadeia válida (somente laboratório; registrado como aviso).</summary>
    public bool AllowUntrustedCertificate { get; set; }

    public int KeepAliveSeconds { get; set; } = 30;

    /// <summary>Clean Session (3.1.1) / Clean Start (5.0).</summary>
    public bool CleanSession { get; set; } = true;

    /// <summary>QoS padrão das publicações por esta conexão.</summary>
    public int Qos { get; set; } = 1;

    public bool AutoReconnect { get; set; } = true;

    public MqttProtocolVersion ProtocolVersion { get; set; } = MqttProtocolVersion.V500;

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string Endpoint => $"{(UseTls ? "mqtts" : "mqtt")}://{Host}:{Port}";

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return Error.Validation(nameof(Name), "Informe o nome da conexão.");
        }
        else if (Name.Trim().Length > MaxNameLength)
        {
            yield return Error.Validation(nameof(Name), $"O nome deve ter no máximo {MaxNameLength} caracteres.");
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            yield return Error.Validation(nameof(Host), "Informe o endereço (IP ou nome) do broker.");
        }
        else if (Host.Trim().Length > 253 || Host.Contains("://", StringComparison.Ordinal) || Host.Trim().Contains(' ', StringComparison.Ordinal))
        {
            yield return Error.Validation(nameof(Host), "Informe só o IP ou nome do broker, sem mqtt:// e sem espaços.");
        }

        if (Port is < 1 or > 65535)
        {
            yield return Error.Validation(nameof(Port), "A porta deve estar entre 1 e 65535.");
        }

        if (ClientId is { Length: > 128 })
        {
            yield return Error.Validation(nameof(ClientId), "O Client ID deve ter no máximo 128 caracteres.");
        }

        if (UserName is { Length: > 256 })
        {
            yield return Error.Validation(nameof(UserName), "O usuário deve ter no máximo 256 caracteres.");
        }

        if (KeepAliveSeconds is < 5 or > 3600)
        {
            yield return Error.Validation(nameof(KeepAliveSeconds), "O keep alive deve estar entre 5 e 3600 segundos.");
        }

        if (Qos is < 0 or > 2)
        {
            yield return Error.Validation(nameof(Qos), "O QoS deve ser 0, 1 ou 2.");
        }

        if (!Enum.IsDefined(ProtocolVersion))
        {
            yield return Error.Validation(nameof(ProtocolVersion), "Versão do protocolo inválida.");
        }

        if (!UseTls && (!string.IsNullOrWhiteSpace(CaCertificatePath) || !string.IsNullOrWhiteSpace(ClientCertificatePath)))
        {
            yield return Error.Validation(nameof(UseTls), "Certificados só são usados com TLS habilitado.");
        }
    }

    /// <summary>Client ID efetivo: o informado ou "codecontrol-datahub-{máquina}-{4 primeiros do Id}".</summary>
    public string EffectiveClientId(string machineName) =>
        !string.IsNullOrWhiteSpace(ClientId)
            ? ClientId.Trim()
            : $"codecontrol-datahub-{machineName.ToLowerInvariant()}-{Id.ToString("N")[^6..]}";
}
