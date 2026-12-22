using System.Globalization;
using CodeControl.Application.Configuration;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Users;

namespace CodeControl.Application.Mqtt;

/// <summary>Como tratar um segredo ao salvar: manter o atual, apagar ou trocar.</summary>
public readonly record struct SecretUpdate(SecretAction Action, string? Value = null)
{
    public static SecretUpdate Keep => new(SecretAction.Keep);

    public static SecretUpdate Clear => new(SecretAction.Clear);

    public static SecretUpdate Set(string value) => new(SecretAction.Set, value);
}

public enum SecretAction
{
    Keep,
    Clear,
    Set,
}

/// <summary>
/// Cadastros de MQTT: conexões com brokers externos, republicações e o broker interno (com seus usuários).
/// Toda alteração exige permissão, é auditada (sem senhas) e avisa o motor para recarregar.
/// </summary>
public sealed class MqttConfigurationService(
    IMqttConnectionRepository connections,
    IMqttPublicationRepository publications,
    IDeviceRepository devices,
    IVariableRepository variables,
    ISettingsRepository settings,
    ISecretProtector secrets,
    IPasswordHasher hasher,
    IAuditRepository audit,
    IUserSession session,
    IConfigurationChangeNotifier notifier,
    TimeProvider clock,
    Core.Licensing.ILicenseProvider? licenses = null)
{
    public const int MinBrokerPasswordLength = 8;

    // ---------------- Conexões externas ----------------

    public Task<IReadOnlyList<MqttConnection>> ListConnectionsAsync(CancellationToken ct = default) => connections.ListAsync(ct);

    public Task<MqttConnection?> GetConnectionAsync(Guid id, CancellationToken ct = default) => connections.GetAsync(id, ct);

    public async Task<Result<MqttConnection>> SaveConnectionAsync(MqttConnection connection, SecretUpdate password, SecretUpdate certificatePassword, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return Result<MqttConnection>.Failure(auth.Errors);
        }

        connection.Name = connection.Name?.Trim() ?? string.Empty;
        connection.Host = connection.Host?.Trim() ?? string.Empty;
        connection.ClientId = Blank(connection.ClientId);
        connection.UserName = Blank(connection.UserName);
        connection.CaCertificatePath = Blank(connection.CaCertificatePath);
        connection.ClientCertificatePath = Blank(connection.ClientCertificatePath);

        var existing = await connections.GetAsync(connection.Id, ct);
        var errors = connection.Validate().ToList();
        if (connection.Name.Length > 0 && await connections.NameExistsAsync(connection.Name, existing is null ? null : connection.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(MqttConnection.Name), $"Já existe uma conexão MQTT chamada \"{connection.Name}\"."));
        }

        foreach (var (path, field) in new[] { (connection.CaCertificatePath, nameof(MqttConnection.CaCertificatePath)), (connection.ClientCertificatePath, nameof(MqttConnection.ClientCertificatePath)) })
        {
            if (path is not null && !File.Exists(path))
            {
                errors.Add(Error.Validation(field, $"Arquivo não encontrado: {path}"));
            }
        }

        if (errors.Count > 0)
        {
            return Result<MqttConnection>.Failure(errors);
        }

        connection.ProtectedPassword = Apply(password, existing?.ProtectedPassword);
        connection.ProtectedClientCertificatePassword = Apply(certificatePassword, existing?.ProtectedClientCertificatePassword);
        var now = clock.GetUtcNow();
        connection.UpdatedAt = now;
        if (existing is null)
        {
            connection.CreatedAt = now;
            await connections.AddAsync(connection, ct);
        }
        else
        {
            connection.CreatedAt = existing.CreatedAt;
            await connections.UpdateAsync(connection, ct);
        }

        await AuditAsync(existing is null ? "Criar conexão MQTT" : "Alterar conexão MQTT", "Conexão MQTT", connection.Id,
            $"{connection.Name} · {connection.Endpoint} · usuário: {connection.UserName ?? "—"} · senha: {(password.Action == SecretAction.Keep ? "mantida" : password.Action == SecretAction.Clear ? "removida" : "alterada")}", ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, connection.Id);
        return connection;
    }

    public async Task<Result> DeleteConnectionAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return auth;
        }

        var connection = await connections.GetAsync(id, ct);
        if (connection is null)
        {
            return Error.NotFound("mqtt.connection.notFound", "Conexão não encontrada.");
        }

        var users = (await devices.ListAsync(ct))
            .Where(d => d.Protocol == ProtocolType.Mqtt && SafeRead(d)?.ConnectionId == id)
            .Select(d => $"dispositivo {d.Name}")
            .Concat((await publications.ListAsync(ct)).Where(p => p.ConnectionId == id).Select(p => $"republicação {p.Name}"))
            .ToList();
        if (users.Count > 0)
        {
            return Error.Conflict("Connection", $"A conexão \"{connection.Name}\" está em uso por: {string.Join(", ", users)}. Troque a conexão desses itens antes de excluir.");
        }

        await connections.DeleteAsync(id, ct);
        await AuditAsync("Excluir conexão MQTT", "Conexão MQTT", id, connection.Name, ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, id);
        return Result.Success();
    }

    // ---------------- Republicações ----------------

    public Task<IReadOnlyList<MqttPublication>> ListPublicationsAsync(CancellationToken ct = default) => publications.ListAsync(ct);

    public async Task<Result<MqttPublication>> SavePublicationAsync(MqttPublication publication, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return Result<MqttPublication>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.FeatureAsync(licenses, Core.Licensing.LicenseFeature.MqttRepublish, ct) is { } licenseError)
        {
            return Result<MqttPublication>.Failure(licenseError);
        }

        publication.Name = publication.Name?.Trim() ?? string.Empty;
        publication.TopicTemplate = publication.TopicTemplate?.Trim() ?? string.Empty;
        publication.VariableIds = [.. publication.VariableIds.Distinct()];
        var existing = await publications.GetAsync(publication.Id, ct);
        var errors = publication.Validate().ToList();
        if (publication.Name.Length > 0 && await publications.NameExistsAsync(publication.Name, existing is null ? null : publication.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(MqttPublication.Name), $"Já existe uma republicação chamada \"{publication.Name}\"."));
        }

        if (publication.ConnectionId is { } connectionId && await connections.GetAsync(connectionId, ct) is null)
        {
            errors.Add(Error.Validation(nameof(MqttPublication.ConnectionId), "Selecione um broker de destino existente."));
        }

        var deviceMap = (await devices.ListAsync(ct)).ToDictionary(d => d.Id);
        foreach (var id in publication.VariableIds)
        {
            var variable = await variables.GetAsync(id, ct);
            if (variable is null || !deviceMap.TryGetValue(variable.DeviceId, out var device))
            {
                errors.Add(Error.Validation(nameof(MqttPublication.VariableIds), "Uma das variáveis selecionadas não existe mais."));
                continue;
            }

            var topic = PublicationTopic.Render(publication.TopicTemplate, device.Name, variable.Name, variable.Group ?? device.Group);
            if (MqttLoopGuard.LoopsBack(publication.ConnectionId, device, variable, topic))
            {
                errors.Add(Error.Validation(nameof(MqttPublication.TopicTemplate),
                    $"Loop de republicação: \"{device.Name}.{variable.Name}\" lê o tópico \"{variable.Address}\" no mesmo broker e seria republicada em \"{topic}\". Use outro tópico ou outro broker."));
            }
        }

        if (errors.Count > 0)
        {
            return Result<MqttPublication>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        publication.UpdatedAt = now;
        if (existing is null)
        {
            publication.CreatedAt = now;
            await publications.AddAsync(publication, ct);
        }
        else
        {
            publication.CreatedAt = existing.CreatedAt;
            await publications.UpdateAsync(publication, ct);
        }

        await AuditAsync(existing is null ? "Criar republicação MQTT" : "Alterar republicação MQTT", "Republicação MQTT", publication.Id,
            string.Create(CultureInfo.InvariantCulture, $"{publication.Name} · {publication.VariableIds.Count} variável(is) → {publication.TopicTemplate} · {publication.Format} · {publication.Trigger}"), ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, publication.Id);
        return publication;
    }

    public async Task<Result> DeletePublicationAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return auth;
        }

        var publication = await publications.GetAsync(id, ct);
        if (publication is null)
        {
            return Error.NotFound("mqtt.publication.notFound", "Republicação não encontrada.");
        }

        await publications.DeleteAsync(id, ct);
        await AuditAsync("Excluir republicação MQTT", "Republicação MQTT", id, publication.Name, ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, id);
        return Result.Success();
    }

    // ---------------- Broker interno ----------------

    public async Task<MqttBrokerSettings> GetBrokerSettingsAsync(CancellationToken ct = default) =>
        MqttBrokerSettings.Read(await settings.GetAsync(MqttBrokerSettings.SettingsKey, ct));

    /// <summary>Salva a configuração do broker (os usuários vêm da configuração atual: use os métodos de usuário).</summary>
    public async Task<Result<MqttBrokerSettings>> SaveBrokerSettingsAsync(MqttBrokerSettings changes, SecretUpdate tlsPassword, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return Result<MqttBrokerSettings>.Failure(auth.Errors);
        }

        var current = await GetBrokerSettingsAsync(ct);
        var next = changes with
        {
            ListenAddress = changes.ListenAddress?.Trim() ?? string.Empty,
            TlsCertificatePath = Blank(changes.TlsCertificatePath),
            Users = current.Users,
            ProtectedTlsCertificatePassword = Apply(tlsPassword, current.ProtectedTlsCertificatePassword),
        };
        var errors = next.Validate().ToList();
        if (next.TlsEnabled && next.TlsCertificatePath is { } path && !File.Exists(path))
        {
            errors.Add(Error.Validation(nameof(MqttBrokerSettings.TlsCertificatePath), $"Arquivo não encontrado: {path}"));
        }

        if (errors.Count > 0)
        {
            return Result<MqttBrokerSettings>.Failure(errors);
        }

        await settings.SetAsync(MqttBrokerSettings.SettingsKey, next.Write(), ct);
        await AuditAsync("Configurar broker MQTT", "Broker MQTT", Guid.Empty,
            string.Create(CultureInfo.InvariantCulture,
                $"{(next.Enabled ? "habilitado" : "desabilitado")} · {next.ListenAddress}:{next.Port}{(next.TlsEnabled ? $" · TLS {next.TlsPort}" : string.Empty)} · anônimo: {(next.AllowAnonymous ? "sim" : "não")} · limite {next.MaxConnections} conexões, {next.MaxPayloadBytes} bytes"), ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, Guid.Empty);
        return next;
    }

    /// <summary>Cria ou altera um usuário do broker. <paramref name="password"/> nulo mantém a senha (só em alteração).</summary>
    public async Task<Result<MqttBrokerSettings>> SaveBrokerUserAsync(
        string userName, string? password, IReadOnlyList<MqttTopicPermission> permissions, bool enabled, bool isNew, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return Result<MqttBrokerSettings>.Failure(auth.Errors);
        }

        userName = userName?.Trim() ?? string.Empty;
        if (MqttBrokerSettings.ValidateUserName(userName) is { } nameError)
        {
            return Error.Validation("UserName", nameError);
        }

        var current = await GetBrokerSettingsAsync(ct);
        var existing = current.FindUser(userName);
        if (isNew && existing is not null)
        {
            return Error.Conflict("UserName", $"Já existe um usuário do broker chamado \"{userName}\".");
        }

        if (!isNew && existing is null)
        {
            return Error.NotFound("mqtt.user.notFound", "Usuário do broker não encontrado.");
        }

        if ((isNew || password is not null) && (password is null || password.Length < MinBrokerPasswordLength))
        {
            return Error.Validation("Password", $"A senha do usuário do broker deve ter pelo menos {MinBrokerPasswordLength} caracteres.");
        }

        if (permissions.Count == 0)
        {
            return Error.Validation("Permissions", "Informe pelo menos uma permissão de tópico (ex.: # para tudo).");
        }

        foreach (var permission in permissions)
        {
            if (MqttTopic.ValidateFilter(permission.Filter) is { } filterError)
            {
                return Error.Validation("Permissions", $"\"{permission.Filter}\": {filterError}");
            }
        }

        var user = new MqttBrokerUser
        {
            UserName = userName,
            PasswordHash = password is null ? existing!.PasswordHash : hasher.Hash(password),
            Enabled = enabled,
            Permissions = [.. permissions],
        };
        var next = current with { Users = [.. current.Users.Where(u => u.UserName != userName), user] };
        var errors = next.Validate().ToList();
        if (errors.Count > 0)
        {
            return Result<MqttBrokerSettings>.Failure(errors);
        }

        await settings.SetAsync(MqttBrokerSettings.SettingsKey, next.Write(), ct);
        await AuditAsync(isNew ? "Criar usuário do broker MQTT" : "Alterar usuário do broker MQTT", "Broker MQTT", Guid.Empty,
            $"{userName} · {(enabled ? "ativo" : "inativo")} · {string.Join(", ", permissions.Select(p => $"{p.Filter} ({(p.CanPublish ? "P" : string.Empty)}{(p.CanSubscribe ? "S" : string.Empty)})"))}{(password is null ? string.Empty : " · senha definida")}", ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, Guid.Empty);
        return next;
    }

    public async Task<Result<MqttBrokerSettings>> RemoveBrokerUserAsync(string userName, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageMqtt);
        if (auth.IsFailure)
        {
            return Result<MqttBrokerSettings>.Failure(auth.Errors);
        }

        var current = await GetBrokerSettingsAsync(ct);
        if (current.FindUser(userName) is null)
        {
            return Error.NotFound("mqtt.user.notFound", "Usuário do broker não encontrado.");
        }

        var next = current with { Users = [.. current.Users.Where(u => u.UserName != userName)] };
        var errors = next.Validate().ToList();
        if (errors.Count > 0)
        {
            return Result<MqttBrokerSettings>.Failure(errors);
        }

        await settings.SetAsync(MqttBrokerSettings.SettingsKey, next.Write(), ct);
        await AuditAsync("Excluir usuário do broker MQTT", "Broker MQTT", Guid.Empty, userName, ct);
        notifier.Notify(ConfigurationChangeKind.MqttChanged, Guid.Empty);
        return next;
    }

    private static MqttDeviceSettings? SafeRead(Device device)
    {
        try
        {
            return MqttDeviceSettings.Read(device.ConnectionSettingsJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private string? Apply(SecretUpdate update, string? current) => update.Action switch
    {
        SecretAction.Clear => null,
        SecretAction.Set when !string.IsNullOrEmpty(update.Value) => secrets.Protect(update.Value),
        SecretAction.Set => null,
        _ => current,
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task AuditAsync(string action, string entityType, Guid id, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, entityType, id == Guid.Empty ? null : id.ToString(), details), ct);
}
