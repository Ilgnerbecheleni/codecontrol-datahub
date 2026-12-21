using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Devices;

namespace CodeControl.DataHub.Domain.Connections;

public enum MqttQos
{
    AtMostOnce = 0,
    AtLeastOnce = 1,
    ExactlyOnce = 2,
}

public sealed record MqttConnectionSettings : ConnectionSettings
{
    public const int DefaultPort = 1883;

    private MqttConnectionSettings(
        string brokerHost, int port, string? clientId, string? baseTopic, MqttQos qos, bool useTls, CredentialRef? credentials)
    {
        BrokerHost = brokerHost;
        Port = port;
        ClientId = clientId;
        BaseTopic = baseTopic;
        Qos = qos;
        UseTls = useTls;
        Credentials = credentials;
    }

    public override ProtocolType Protocol => ProtocolType.Mqtt;

    public string BrokerHost { get; }

    public int Port { get; }

    public string? ClientId { get; }

    /// <summary>Prefixo somado ao tópico de cada variável.</summary>
    public string? BaseTopic { get; }

    public MqttQos Qos { get; }

    public bool UseTls { get; }

    public CredentialRef? Credentials { get; }

    public static Result<MqttConnectionSettings> Create(
        string brokerHost,
        int port = DefaultPort,
        string? clientId = null,
        string? baseTopic = null,
        MqttQos qos = MqttQos.AtLeastOnce,
        bool useTls = false,
        CredentialRef? credentials = null)
    {
        var errors = new List<Error>();
        if (!HostName.IsValid(brokerHost))
        {
            errors.Add(Error.Validation("mqtt.brokerHost", "Host do broker inválido."));
        }

        if (port is < 1 or > 65535)
        {
            errors.Add(Error.Validation("mqtt.port", "A porta deve estar entre 1 e 65535."));
        }

        if (!Enum.IsDefined(qos))
        {
            errors.Add(Error.Validation("mqtt.qos", "QoS deve ser 0, 1 ou 2."));
        }

        baseTopic = string.IsNullOrWhiteSpace(baseTopic) ? null : baseTopic.Trim().TrimEnd('/');
        if (baseTopic is not null && baseTopic.IndexOfAny(['+', '#', '\0']) >= 0)
        {
            errors.Add(Error.Validation("mqtt.baseTopic", "O tópico base não pode conter curingas (+, #)."));
        }

        clientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        if (clientId is { Length: > 128 })
        {
            errors.Add(Error.Validation("mqtt.clientId", "O client id deve ter até 128 caracteres."));
        }

        return errors.Count == 0
            ? new MqttConnectionSettings(brokerHost.Trim(), port, clientId, baseTopic, qos, useTls, credentials)
            : Result<MqttConnectionSettings>.Failure(errors);
    }
}
