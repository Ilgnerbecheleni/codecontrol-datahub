using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeControl.Core.Values;

namespace CodeControl.Contracts.Ipc;

/// <summary>
/// Protocolo entre a interface e o serviço, sobre Named Pipes.
/// <para>
/// Cada mensagem é um JSON UTF-8 precedido do tamanho em 4 bytes (little-endian). O cliente envia um
/// <see cref="RuntimeRequest"/> e aguarda o <see cref="RuntimeResponse"/> com o mesmo <c>Id</c>.
/// O campo <c>Version</c> permite que versões diferentes do aplicativo detectem incompatibilidade
/// em vez de interpretar dados errados.
/// </para>
/// </summary>
public static class RuntimeProtocol
{
    public const int Version = 9; // 9: teste de banco não salvo (etapa 10); 2: Write (etapa 3); 3: Mqtt (etapa 4); 4: Storage (etapa 5); 5: consulta do histórico (etapa 6); 6: alarmes (etapa 7); 7: relatórios (etapa 8); 8: licença (etapa 9)

    public const string DefaultPipeName = "CodeControl.DataHub.Runtime";

    /// <summary>Limite de uma mensagem. Protege o serviço de clientes defeituosos ou maliciosos.</summary>
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    /// <summary>Quantidade máxima de linhas de log devolvidas por consulta.</summary>
    public const int MaxLogsPerPoll = 500;

    public static JsonSerializerOptions Json { get; } = CreateJson();

    /// <summary>Nome do pipe: <c>--pipe-name</c>, variável CODECONTROL_DATAHUB_PIPE ou o padrão.</summary>
    public static string ResolvePipeName(string[]? args)
    {
        if (args is not null)
        {
            var index = Array.IndexOf(args, "--pipe-name");
            if (index >= 0 && index + 1 < args.Length && !string.IsNullOrWhiteSpace(args[index + 1]))
            {
                return args[index + 1];
            }
        }

        return Environment.GetEnvironmentVariable("CODECONTROL_DATAHUB_PIPE") is { Length: > 0 } fromEnv ? fromEnv : DefaultPipeName;
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (payload.Length > MaxMessageBytes)
        {
            throw new InvalidDataException($"Mensagem de {payload.Length} bytes excede o limite de {MaxMessageBytes} bytes.");
        }

        var buffer = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length);
        payload.CopyTo(buffer, 4);
        await stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Lê uma mensagem. Retorna null se a outra ponta fechou a conexão de forma limpa.</summary>
    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[4];
        if (!await ReadExactlyOrEndAsync(stream, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageBytes)
        {
            throw new InvalidDataException($"Tamanho de mensagem inválido: {length} bytes.");
        }

        var payload = new byte[length];
        if (!await ReadExactlyOrEndAsync(stream, payload, ct).ConfigureAwait(false))
        {
            throw new EndOfStreamException("Conexão encerrada no meio de uma mensagem.");
        }

        return JsonSerializer.Deserialize<T>(payload, Json)
               ?? throw new InvalidDataException("Mensagem vazia.");
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return read == 0 ? false : throw new EndOfStreamException("Conexão encerrada no meio de uma mensagem.");
            }

            read += n;
        }

        return true;
    }

    private static JsonSerializerOptions CreateJson()
    {
        // NaN/Infinito podem aparecer em leituras de equipamentos; o JSON padrão não os aceita como número.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new VariableValueJsonConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

public enum RuntimeCommand
{
    /// <summary>Apresentação: versão do protocolo e dados do servidor.</summary>
    Hello,

    /// <summary>Estado completo (estatísticas, dispositivos, variáveis) + logs novos.</summary>
    Poll,
    Start,
    Pause,
    Stop,
    Reload,
    TestConnection,

    /// <summary>Escrita de valor numa variável (etapa 3).</summary>
    Write,

    /// <summary>Operações de MQTT: broker, explorer, conexões e republicações (etapa 4).</summary>
    Mqtt,

    /// <summary>Armazenamento: estado, testes, estrutura, tabelas, limpeza e compactação (etapa 5).</summary>
    Storage,

    /// <summary>Alarmes: ativos, reconhecimento, histórico de eventos e notificações (etapa 7).</summary>
    Alarms,

    /// <summary>Relatórios programados: situação, gerações e "gerar agora" (etapa 8).</summary>
    Reports,

    /// <summary>Licença: situação e ativação, conferidas no serviço (etapa 9).</summary>
    License,
}

public enum LicenseOperation
{
    Status,
    Activate,
}

public sealed record LicenseRequest(LicenseOperation Operation, string? LicenseText = null);

public sealed record LicenseResponse(Core.Licensing.LicenseStatus Status, bool? Activated = null, string? Message = null);

public enum ReportOperation
{
    Status,
    Runs,
    RunNow,
}

public sealed record ReportRequest(ReportOperation Operation, Guid? ReportId = null, int Max = 0);

public sealed record ReportResponse(ReportStatus? Status = null, IReadOnlyList<ReportRun>? Runs = null, ReportRun? Run = null);

public static class ReportRequestDispatcher
{
    public static async Task<ReportResponse> DispatchAsync(IReportRuntime reports, ReportRequest request, string user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(request);
        return request.Operation switch
        {
            ReportOperation.Status => new ReportResponse(Status: await reports.GetStatusAsync(ct).ConfigureAwait(false)),
            ReportOperation.Runs => new ReportResponse(Runs: await reports.GetRunsAsync(Math.Clamp(request.Max <= 0 ? 200 : request.Max, 1, 1000), ct).ConfigureAwait(false)),
            ReportOperation.RunNow => new ReportResponse(Run: await reports.RunNowAsync(request.ReportId ?? throw new InvalidDataException("Informe o relatório."), user, ct).ConfigureAwait(false)),
            _ => throw new InvalidDataException($"Operação de relatórios inválida: {request.Operation}."),
        };
    }
}

public enum AlarmOperation
{
    Summary,
    Active,
    Acknowledge,
    Events,
    Notifications,
    TestEmail,
    RetryNotifications,
}

public sealed record AlarmRequest(AlarmOperation Operation, Guid? AlarmId = null, string? Comment = null, AlarmEventQuery? Query = null, int Max = 0, string? Recipient = null);

public sealed record AlarmResponse(
    AlarmSummary? Summary = null,
    IReadOnlyList<ActiveAlarm>? Active = null,
    AlarmOperationResult? Result = null,
    AlarmEventPage? Events = null,
    IReadOnlyList<NotificationRecord>? Notifications = null);

/// <summary>Traduz um <see cref="AlarmRequest"/> em chamada ao <see cref="IAlarmRuntime"/> (lado do serviço).</summary>
public static class AlarmRequestDispatcher
{
    public const int MaxNotifications = 1000;

    public static async Task<AlarmResponse> DispatchAsync(IAlarmRuntime alarms, AlarmRequest request, string user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(alarms);
        ArgumentNullException.ThrowIfNull(request);
        return request.Operation switch
        {
            AlarmOperation.Summary => new AlarmResponse(Summary: await alarms.GetSummaryAsync(ct).ConfigureAwait(false)),
            AlarmOperation.Active => new AlarmResponse(Active: await alarms.GetActiveAsync(ct).ConfigureAwait(false)),
            AlarmOperation.Acknowledge => new AlarmResponse(Result: await alarms.AcknowledgeAsync(request.AlarmId, user, request.Comment, ct).ConfigureAwait(false)),
            AlarmOperation.Events => new AlarmResponse(Events: await alarms.QueryEventsAsync(request.Query ?? throw new InvalidDataException("Informe a consulta."), ct).ConfigureAwait(false)),
            AlarmOperation.Notifications => new AlarmResponse(Notifications: await alarms.GetNotificationsAsync(Math.Clamp(request.Max <= 0 ? 200 : request.Max, 1, MaxNotifications), ct).ConfigureAwait(false)),
            AlarmOperation.TestEmail => new AlarmResponse(Result: await alarms.SendTestEmailAsync(request.Recipient ?? throw new InvalidDataException("Informe o destinatário."), user, ct).ConfigureAwait(false)),
            AlarmOperation.RetryNotifications => new AlarmResponse(Result: await alarms.RetryFailedNotificationsAsync(user, ct).ConfigureAwait(false)),
            _ => throw new InvalidDataException($"Operação de alarmes inválida: {request.Operation}."),
        };
    }
}

public enum StorageOperation
{
    Status,
    TestDatabase,
    InspectStructure,
    ApplyStructure,
    ListTables,
    PreviewTable,
    Cleanup,
    Compact,
    QueryHistory,
    ReadHistory,
    TestDatabaseSettings,
}

public sealed record StorageRequest(
    StorageOperation Operation, Guid? DatabaseId = null, string? Fingerprint = null, string? Table = null, int MaxRows = 0,
    HistoryQuery? Query = null, HistoryRawRequest? Raw = null, Core.Storage.ExternalDatabase? Draft = null);

public sealed record StorageResponse(
    StorageStatus? Status = null,
    StorageOperationResult? Result = null,
    StructurePlan? Plan = null,
    IReadOnlyList<string>? Tables = null,
    TablePreview? Preview = null,
    HistoryResult? History = null,
    HistoryRawPage? RawPage = null);

/// <summary>Traduz um <see cref="StorageRequest"/> em chamada ao <see cref="IStorageRuntime"/> (lado do serviço).</summary>
public static class StorageRequestDispatcher
{
    public static async Task<StorageResponse> DispatchAsync(IStorageRuntime storage, StorageRequest request, string user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(request);
        return request.Operation switch
        {
            StorageOperation.Status => new StorageResponse(Status: await storage.GetStatusAsync(ct).ConfigureAwait(false)),
            StorageOperation.TestDatabase => new StorageResponse(Result: await storage.TestDatabaseAsync(request.DatabaseId ?? throw new InvalidDataException("Informe o banco."), ct).ConfigureAwait(false)),
            StorageOperation.TestDatabaseSettings => new StorageResponse(Result: await storage.TestDatabaseSettingsAsync(request.Draft ?? throw new InvalidDataException("Informe os dados do banco."), ct).ConfigureAwait(false)),
            StorageOperation.InspectStructure => new StorageResponse(Plan: await storage.InspectStructureAsync(request.DatabaseId, ct).ConfigureAwait(false)),
            StorageOperation.ApplyStructure => new StorageResponse(Result: await storage.ApplyStructureAsync(request.DatabaseId, request.Fingerprint ?? string.Empty, user, ct).ConfigureAwait(false)),
            StorageOperation.ListTables => new StorageResponse(Tables: await storage.ListTablesAsync(request.DatabaseId, ct).ConfigureAwait(false)),
            StorageOperation.PreviewTable => new StorageResponse(Preview: await storage.PreviewTableAsync(request.DatabaseId, request.Table ?? throw new InvalidDataException("Informe a tabela."), request.MaxRows, ct).ConfigureAwait(false)),
            StorageOperation.Cleanup => new StorageResponse(Result: await storage.RunCleanupAsync(user, ct).ConfigureAwait(false)),
            StorageOperation.Compact => new StorageResponse(Result: await storage.CompactAsync(user, ct).ConfigureAwait(false)),
            StorageOperation.QueryHistory => new StorageResponse(History: await storage.QueryHistoryAsync(request.Query ?? throw new InvalidDataException("Informe a consulta."), ct).ConfigureAwait(false)),
            StorageOperation.ReadHistory => new StorageResponse(RawPage: await storage.ReadHistoryAsync(request.Raw ?? throw new InvalidDataException("Informe a leitura."), ct).ConfigureAwait(false)),
            _ => throw new InvalidDataException($"Operação de armazenamento inválida: {request.Operation}."),
        };
    }
}

public enum MqttOperation
{
    BrokerStatus,
    BrokerClients,
    DisconnectClient,
    ConnectionStatuses,
    PublicationStatuses,
    ExplorerTopics,
    ExplorerHistory,
    Publish,
    TestConnection,
}

public sealed record MqttRequest(
    MqttOperation Operation,
    Guid? ConnectionId = null,
    string? ClientId = null,
    string? Topic = null,
    string? Search = null,
    int Max = 0,
    MqttPublishRequest? Publish = null);

public sealed record MqttResponse(
    MqttBrokerStatus? Broker = null,
    IReadOnlyList<MqttBrokerClient>? Clients = null,
    MqttOperationResult? Result = null,
    IReadOnlyList<MqttConnectionStatus>? Connections = null,
    IReadOnlyList<MqttPublicationStatus>? Publications = null,
    MqttExplorerSnapshot? Explorer = null,
    IReadOnlyList<MqttExplorerMessage>? History = null);

/// <summary>Traduz um <see cref="MqttRequest"/> em chamada ao <see cref="IMqttRuntime"/> (lado do serviço).</summary>
public static class MqttRequestDispatcher
{
    public const int MaxExplorerTopics = 2000;

    public static async Task<MqttResponse> DispatchAsync(IMqttRuntime mqtt, MqttRequest request, string user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mqtt);
        ArgumentNullException.ThrowIfNull(request);
        return request.Operation switch
        {
            MqttOperation.BrokerStatus => new MqttResponse(Broker: await mqtt.GetBrokerStatusAsync(ct).ConfigureAwait(false)),
            MqttOperation.BrokerClients => new MqttResponse(Clients: await mqtt.GetBrokerClientsAsync(ct).ConfigureAwait(false)),
            MqttOperation.DisconnectClient => new MqttResponse(Result: await mqtt.DisconnectClientAsync(Required(request.ClientId, "ClientId"), user, ct).ConfigureAwait(false)),
            MqttOperation.ConnectionStatuses => new MqttResponse(Connections: await mqtt.GetConnectionStatusesAsync(ct).ConfigureAwait(false)),
            MqttOperation.PublicationStatuses => new MqttResponse(Publications: await mqtt.GetPublicationStatusesAsync(ct).ConfigureAwait(false)),
            MqttOperation.ExplorerTopics => new MqttResponse(Explorer: await mqtt.GetExplorerTopicsAsync(
                request.ConnectionId, request.Search, Math.Clamp(request.Max <= 0 ? 500 : request.Max, 1, MaxExplorerTopics), ct).ConfigureAwait(false)),
            MqttOperation.ExplorerHistory => new MqttResponse(History: await mqtt.GetExplorerHistoryAsync(request.ConnectionId, Required(request.Topic, "Topic"), ct).ConfigureAwait(false)),
            MqttOperation.Publish => new MqttResponse(Result: await mqtt.PublishAsync(request.Publish ?? throw new InvalidDataException("Publicação sem dados."), user, ct).ConfigureAwait(false)),
            MqttOperation.TestConnection => new MqttResponse(Result: await mqtt.TestConnectionAsync(request.ConnectionId ?? throw new InvalidDataException("Informe a conexão."), ct).ConfigureAwait(false)),
            _ => throw new InvalidDataException($"Operação MQTT inválida: {request.Operation}."),
        };
    }

    private static string Required(string? value, string name) =>
        string.IsNullOrEmpty(value) ? throw new InvalidDataException($"Campo obrigatório ausente: {name}.") : value;
}

/// <param name="User">Usuário autenticado na interface, para auditoria no log do serviço.</param>
/// <param name="LogsAfter">No <see cref="RuntimeCommand.Poll"/>, devolve logs com sequência maior que esta.</param>
public sealed record RuntimeRequest(
    int Version,
    long Id,
    RuntimeCommand Command,
    string? User = null,
    long LogsAfter = 0,
    Guid? DeviceId = null,
    Guid? VariableId = null,
    VariableValue? Value = null,
    MqttRequest? Mqtt = null,
    StorageRequest? Storage = null,
    AlarmRequest? Alarms = null,
    ReportRequest? Reports = null,
    LicenseRequest? License = null);

public sealed record RuntimeResponse(
    long Id,
    bool Ok,
    string? Error = null,
    RuntimeServerInfo? Server = null,
    RuntimePollResult? Poll = null,
    ConnectionTestResult? Test = null,
    WriteValueResult? Write = null,
    MqttResponse? Mqtt = null,
    StorageResponse? Storage = null,
    AlarmResponse? Alarms = null,
    ReportResponse? Reports = null,
    LicenseResponse? License = null);

public sealed record RuntimeServerInfo(
    int ProtocolVersion,
    string ServerVersion,
    string HostDescription,
    int ProcessId,
    string MachineName,
    DateTimeOffset StartedAt,
    string DataDirectory);

public sealed record RuntimePollResult(
    AcquisitionState State,
    RuntimeStatistics Statistics,
    IReadOnlyList<DeviceRuntimeStatus> Devices,
    IReadOnlyList<VariableSnapshot> Variables,
    IReadOnlyList<LogEntry> Logs);

/// <summary>
/// <see cref="VariableValue"/> é um struct imutável com construtor privado; este conversor define um
/// formato JSON explícito e estável: <c>{"k":"Number","n":1.5}</c>.
/// </summary>
public sealed class VariableValueJsonConverter : JsonConverter<VariableValue>
{
    public override VariableValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("VariableValue deve ser um objeto.");
        }

        var kind = ValueKind.None;
        double number = 0;
        var boolean = false;
        string? text = null;
        DateTimeOffset date = default;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "k": kind = Enum.Parse<ValueKind>(reader.GetString() ?? nameof(ValueKind.None)); break;
                case "n": number = reader.TokenType == JsonTokenType.String ? double.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : reader.GetDouble(); break;
                case "b": boolean = reader.GetBoolean(); break;
                case "t": text = reader.GetString(); break;
                case "d": date = reader.GetDateTimeOffset(); break;
                default: reader.Skip(); break;
            }
        }

        return kind switch
        {
            ValueKind.Number => VariableValue.FromNumber(number),
            ValueKind.Boolean => VariableValue.FromBoolean(boolean),
            ValueKind.Text => VariableValue.FromText(text ?? string.Empty),
            ValueKind.DateTime => VariableValue.FromDateTime(date),
            _ => VariableValue.None,
        };
    }

    public override void Write(Utf8JsonWriter writer, VariableValue value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartObject();
        writer.WriteString("k", value.Kind.ToString());
        switch (value.Kind)
        {
            case ValueKind.Number when double.IsFinite(value.Number):
                writer.WriteNumber("n", value.Number);
                break;
            case ValueKind.Number:
                writer.WriteString("n", value.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case ValueKind.Boolean:
                writer.WriteBoolean("b", value.Boolean);
                break;
            case ValueKind.Text:
                writer.WriteString("t", value.Text);
                break;
            case ValueKind.DateTime:
                writer.WriteString("d", value.DateTime);
                break;
        }

        writer.WriteEndObject();
    }
}
