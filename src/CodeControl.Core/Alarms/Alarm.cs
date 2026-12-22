using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using CodeControl.Core.Common;

namespace CodeControl.Core.Alarms;

/// <summary>Tipos de alarme (seção 22). Os quatro primeiros e o digital olham o valor de uma variável.</summary>
public enum AlarmKind
{
    /// <summary>Muito alto: valor &gt; limite.</summary>
    HighHigh,

    /// <summary>Alto: valor &gt; limite.</summary>
    High,

    /// <summary>Baixo: valor &lt; limite.</summary>
    Low,

    /// <summary>Muito baixo: valor &lt; limite.</summary>
    LowLow,

    /// <summary>Estado digital: valor igual ao estado configurado.</summary>
    DigitalState,

    /// <summary>Dispositivo sem comunicação.</summary>
    CommunicationLoss,

    /// <summary>Variável sem leitura boa há mais que o limite (segundos).</summary>
    Stale,

    /// <summary>Banco de dados externo indisponível ou histórico local bloqueado.</summary>
    DatabaseFailure,

    /// <summary>Conexão MQTT externa desconectada.</summary>
    MqttFailure,

    /// <summary>Espaço livre no disco do histórico abaixo do limite (MB).</summary>
    LowDiskSpace,

    /// <summary>Buffer offline de um banco acima do limite (% da capacidade).</summary>
    BufferNearLimit,
}

public enum AlarmPriority
{
    Info,
    Low,
    Medium,
    High,
    Critical,
}

public enum AlarmEventType
{
    Activated,
    Normalized,
    Acknowledged,
}

/// <summary>Estado de um alarme na lista de ativos (modelo ISA-18.2 simplificado).</summary>
public enum AlarmState
{
    /// <summary>Condição presente e ainda não reconhecida.</summary>
    ActiveUnacknowledged,

    /// <summary>Condição presente, já reconhecida.</summary>
    ActiveAcknowledged,

    /// <summary>Condição voltou ao normal, mas ainda falta o reconhecimento.</summary>
    NormalUnacknowledged,
}

/// <summary>Cadastro de um alarme. Guardado como documento JSON no config.db (tabela Alarms).</summary>
public sealed partial class AlarmDefinition
{
    public const int MaxNameLength = 120;
    public const int MaxMessageLength = 2000;
    public const int MaxDelaySeconds = 24 * 3600;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public bool Enabled { get; set; } = true;

    public AlarmKind Kind { get; set; } = AlarmKind.High;

    /// <summary>Variável avaliada (tipos de valor, digital e sem atualização).</summary>
    public Guid? VariableId { get; set; }

    /// <summary>Dispositivo (perda de comunicação). Nulo nos alarmes de sistema = qualquer um.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>Banco externo (falha de banco / buffer) ou conexão MQTT (falha de MQTT). Nulo = qualquer um.</summary>
    public Guid? TargetId { get; set; }

    /// <summary>Limite: valor (alto/baixo), segundos (sem atualização), MB livres (disco) ou % do buffer.</summary>
    public double? Limit { get; set; }

    /// <summary>Estado que dispara o alarme digital (true = alarme quando ligado).</summary>
    public bool DigitalState { get; set; } = true;

    /// <summary>Banda morta para normalizar: alto só normaliza abaixo de limite − histerese (baixo: acima de limite + histerese).</summary>
    public double Hysteresis { get; set; }

    /// <summary>A condição precisa durar este tempo para ativar (evita disparo por pico rápido).</summary>
    public int ActivationDelaySeconds { get; set; }

    /// <summary>A condição precisa ter sumido por este tempo para normalizar (evita liga/desliga).</summary>
    public int NormalizationDelaySeconds { get; set; }

    public AlarmPriority Priority { get; set; } = AlarmPriority.Medium;

    public bool RequiresAcknowledgement { get; set; } = true;

    public Guid? NotificationGroupId { get; set; }

    /// <summary>Mensagem com campos dinâmicos ({AlarmName}, {Value}...). Vazia = texto padrão.</summary>
    public string? Message { get; set; }

    /// <summary>Assunto do e-mail com campos dinâmicos. Vazio = "[Prioridade] Nome do alarme – estado".</summary>
    public string? Subject { get; set; }

    public bool NotifyOnActivation { get; set; } = true;

    public bool NotifyOnNormalization { get; set; }

    /// <summary>Reenvia a notificação enquanto o alarme seguir ativo e sem reconhecimento (0 = não repete).</summary>
    public int RepeatMinutes { get; set; }

    /// <summary>Intervalo mínimo entre notificações deste alarme (anti-repetição), em minutos.</summary>
    public int MinNotificationIntervalMinutes { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public static bool UsesVariable(AlarmKind kind) => kind is AlarmKind.HighHigh or AlarmKind.High or AlarmKind.Low or AlarmKind.LowLow or AlarmKind.DigitalState or AlarmKind.Stale;

    public static bool UsesLimit(AlarmKind kind) => kind is not (AlarmKind.DigitalState or AlarmKind.CommunicationLoss or AlarmKind.DatabaseFailure or AlarmKind.MqttFailure);

    public static bool UsesHysteresis(AlarmKind kind) => kind is AlarmKind.HighHigh or AlarmKind.High or AlarmKind.Low or AlarmKind.LowLow or AlarmKind.LowDiskSpace or AlarmKind.BufferNearLimit;

    public static bool IsSystem(AlarmKind kind) => kind is AlarmKind.DatabaseFailure or AlarmKind.MqttFailure or AlarmKind.LowDiskSpace or AlarmKind.BufferNearLimit;

    public AlarmDefinition Clone() => (AlarmDefinition)MemberwiseClone();

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return Error.Validation(nameof(Name), "Informe o nome do alarme.");
        }
        else if (Name.Length > MaxNameLength)
        {
            yield return Error.Validation(nameof(Name), $"O nome pode ter até {MaxNameLength} caracteres.");
        }

        if (!Enum.IsDefined(Kind))
        {
            yield return Error.Validation(nameof(Kind), "Tipo de alarme desconhecido.");
        }

        if (!Enum.IsDefined(Priority))
        {
            yield return Error.Validation(nameof(Priority), "Prioridade desconhecida.");
        }

        if (UsesVariable(Kind) && VariableId is null)
        {
            yield return Error.Validation(nameof(VariableId), "Escolha a variável do alarme.");
        }

        if (Kind == AlarmKind.CommunicationLoss && DeviceId is null)
        {
            yield return Error.Validation(nameof(DeviceId), "Escolha o dispositivo monitorado.");
        }

        if (UsesLimit(Kind))
        {
            if (Limit is not { } limit || !double.IsFinite(limit))
            {
                yield return Error.Validation(nameof(Limit), "Informe o limite do alarme.");
            }
            else if (Kind == AlarmKind.Stale && limit < 1)
            {
                yield return Error.Validation(nameof(Limit), "O tempo sem atualização deve ser de pelo menos 1 segundo.");
            }
            else if (Kind == AlarmKind.LowDiskSpace && limit <= 0)
            {
                yield return Error.Validation(nameof(Limit), "Informe o espaço livre mínimo em MB (maior que zero).");
            }
            else if (Kind == AlarmKind.BufferNearLimit && limit is <= 0 or > 100)
            {
                yield return Error.Validation(nameof(Limit), "O limite do buffer deve ficar entre 1 e 100 %.");
            }
        }

        if (!double.IsFinite(Hysteresis) || Hysteresis < 0)
        {
            yield return Error.Validation(nameof(Hysteresis), "A histerese não pode ser negativa.");
        }

        if (ActivationDelaySeconds is < 0 or > MaxDelaySeconds || NormalizationDelaySeconds is < 0 or > MaxDelaySeconds)
        {
            yield return Error.Validation(nameof(ActivationDelaySeconds), "Os atrasos devem ficar entre 0 e 86 400 segundos (24 h).");
        }

        if (RepeatMinutes is < 0 or > 7 * 24 * 60)
        {
            yield return Error.Validation(nameof(RepeatMinutes), "A repetição deve ficar entre 0 (não repete) e 10 080 minutos (7 dias).");
        }

        if (MinNotificationIntervalMinutes is < 0 or > 24 * 60)
        {
            yield return Error.Validation(nameof(MinNotificationIntervalMinutes), "O intervalo mínimo entre notificações deve ficar entre 0 e 1 440 minutos.");
        }

        if (Message is { Length: > MaxMessageLength })
        {
            yield return Error.Validation(nameof(Message), $"A mensagem pode ter até {MaxMessageLength} caracteres.");
        }

        if (Subject is { Length: > 200 })
        {
            yield return Error.Validation(nameof(Subject), "O assunto pode ter até 200 caracteres.");
        }

        foreach (var field in MessageTemplate.UnknownFields(Message).Concat(MessageTemplate.UnknownFields(Subject)).Distinct())
        {
            yield return Error.Validation(nameof(Message), $"Campo desconhecido na mensagem: {{{field}}}. Use {string.Join(", ", MessageTemplate.Fields.Select(f => "{" + f + "}"))}.");
        }

        if (Description is { Length: > 500 })
        {
            yield return Error.Validation(nameof(Description), "A descrição pode ter até 500 caracteres.");
        }
    }

    /// <summary>Texto curto da condição, para listas e e-mails (ex.: "&gt; 900 °C").</summary>
    public string DescribeCondition(string? unit = null)
    {
        var u = string.IsNullOrWhiteSpace(unit) ? string.Empty : " " + unit;
        var limit = Limit?.ToString("0.###", CultureInfo.CurrentCulture) ?? "?";
        return Kind switch
        {
            AlarmKind.HighHigh or AlarmKind.High => $"> {limit}{u}",
            AlarmKind.Low or AlarmKind.LowLow => $"< {limit}{u}",
            AlarmKind.DigitalState => DigitalState ? "= ligado" : "= desligado",
            AlarmKind.Stale => $"sem leitura boa há mais de {limit} s",
            AlarmKind.CommunicationLoss => "sem comunicação",
            AlarmKind.DatabaseFailure => "banco indisponível",
            AlarmKind.MqttFailure => "conexão MQTT desconectada",
            AlarmKind.LowDiskSpace => $"menos de {limit} MB livres",
            AlarmKind.BufferNearLimit => $"buffer acima de {limit} %",
            _ => string.Empty,
        };
    }

    public static string KindName(AlarmKind kind) => kind switch
    {
        AlarmKind.HighHigh => "Muito alto",
        AlarmKind.High => "Alto",
        AlarmKind.Low => "Baixo",
        AlarmKind.LowLow => "Muito baixo",
        AlarmKind.DigitalState => "Estado digital",
        AlarmKind.CommunicationLoss => "Perda de comunicação",
        AlarmKind.Stale => "Variável sem atualização",
        AlarmKind.DatabaseFailure => "Falha de banco de dados",
        AlarmKind.MqttFailure => "Falha de MQTT",
        AlarmKind.LowDiskSpace => "Espaço em disco insuficiente",
        AlarmKind.BufferNearLimit => "Buffer próximo do limite",
        _ => kind.ToString(),
    };

    public static string PriorityName(AlarmPriority priority) => priority switch
    {
        AlarmPriority.Info => "Informativo",
        AlarmPriority.Low => "Baixo",
        AlarmPriority.Medium => "Médio",
        AlarmPriority.High => "Alto",
        AlarmPriority.Critical => "Crítico",
        _ => priority.ToString(),
    };
}

/// <summary>Grupo de destinatários de notificação (seção 23).</summary>
public sealed class NotificationGroup
{
    public const int MaxRecipients = 50;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public List<string> Recipients { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public IEnumerable<Error> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80)
        {
            yield return Error.Validation(nameof(Name), "Informe o nome do grupo (até 80 caracteres).");
        }

        if (Recipients.Count == 0)
        {
            yield return Error.Validation(nameof(Recipients), "Informe ao menos um destinatário.");
        }
        else if (Recipients.Count > MaxRecipients)
        {
            yield return Error.Validation(nameof(Recipients), $"Um grupo pode ter até {MaxRecipients} destinatários.");
        }

        foreach (var address in Recipients.Where(a => !EmailAddress.IsValid(a)))
        {
            yield return Error.Validation(nameof(Recipients), $"Endereço de e-mail inválido: \"{address}\".");
        }
    }
}

public static class EmailAddress
{
    /// <summary>Endereço simples "nome@dominio" (sem nome de exibição, sem vírgulas).</summary>
    public static bool IsValid(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 254 || address.Contains(',', StringComparison.Ordinal) || address.Contains(';', StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var parsed = new MailAddress(address);
            return parsed.Address == address.Trim() && parsed.Host.Contains('.', StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Divide uma lista digitada (vírgula, ponto e vírgula ou quebra de linha) em endereços.</summary>
    public static List<string> Split(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : [.. text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
}

public enum SmtpSecurity
{
    /// <summary>STARTTLS quando o servidor oferece (porta 587 típica).</summary>
    Auto,

    /// <summary>STARTTLS obrigatório.</summary>
    StartTls,

    /// <summary>TLS desde a conexão (porta 465 típica).</summary>
    Tls,

    /// <summary>Sem criptografia (só em rede interna confiável).</summary>
    None,
}

/// <summary>
/// Servidor SMTP (seção 23). A senha fica protegida (DPAPI da máquina) em <see cref="ProtectedPassword"/> e nunca
/// aparece em log nem volta para a interface.
/// </summary>
public sealed class SmtpSettings
{
    public const string SettingsKey = "notifications.smtp";

    public bool Enabled { get; set; }

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    public string? User { get; set; }

    public string? ProtectedPassword { get; set; }

    public string FromAddress { get; set; } = string.Empty;

    public string? FromName { get; set; } = "CodeControl DataHub";

    /// <summary>Limite global de e-mails por hora (anti-excesso). Acima dele, os envios esperam; nada é descartado.</summary>
    public int MaxPerHour { get; set; } = 60;

    public int TimeoutSeconds { get; set; } = 30;

    public IEnumerable<Error> Validate()
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host.Any(char.IsWhiteSpace))
        {
            yield return Error.Validation(nameof(Host), "Informe o servidor SMTP.");
        }

        if (Port is < 1 or > 65535)
        {
            yield return Error.Validation(nameof(Port), "Porta SMTP inválida (1 a 65535).");
        }

        if (!EmailAddress.IsValid(FromAddress))
        {
            yield return Error.Validation(nameof(FromAddress), "Informe um remetente válido (ex.: datahub@empresa.com.br).");
        }

        if (MaxPerHour is < 1 or > 10000)
        {
            yield return Error.Validation(nameof(MaxPerHour), "O limite por hora deve ficar entre 1 e 10 000 e-mails.");
        }

        if (TimeoutSeconds is < 5 or > 300)
        {
            yield return Error.Validation(nameof(TimeoutSeconds), "O tempo limite deve ficar entre 5 e 300 segundos.");
        }
    }
}

/// <summary>Campos dinâmicos das mensagens (seção 23): {DeviceName}, {VariableName}, {Value}, {Unit}, {Timestamp}, {AlarmName}, {Priority}, {Limit}.</summary>
public static partial class MessageTemplate
{
    public static readonly IReadOnlyList<string> Fields = ["DeviceName", "VariableName", "Value", "Unit", "Timestamp", "AlarmName", "Priority", "Limit", "Condition", "State"];

    /// <summary>Troca os campos conhecidos; campos desconhecidos ficam como estão (o usuário vê o erro de digitação).</summary>
    public static string Render(string template, IReadOnlyDictionary<string, string?> values) =>
        Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v ?? string.Empty : m.Value);

    public static IEnumerable<string> UnknownFields(string? template) =>
        template is null ? [] : Placeholder().Matches(template).Select(m => m.Groups[1].Value).Where(f => !Fields.Contains(f)).Distinct();

    /// <summary>Remove quebras de linha (cabeçalho de e-mail não pode ter CR/LF: evita injeção de cabeçalho).</summary>
    public static string SingleLine(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(char.IsControl(c) ? ' ' : c);
        }

        return sb.ToString().Trim();
    }

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Placeholder();
}
