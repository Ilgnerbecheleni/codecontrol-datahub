using System.Text.Json;
using CodeControl.Application.Configuration;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Security;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Alarms;
using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Alarms;

/// <summary>
/// Cadastro de alarmes, grupos de notificação e SMTP (seções 22 e 23). Exige permissão de configuração, fica na
/// auditoria e avisa o motor (que recarrega os alarmes sem perder o estado dos que continuam no cadastro).
/// </summary>
public sealed class AlarmConfigurationService(
    IAlarmRepository alarms,
    INotificationGroupRepository groups,
    IVariableRepository variables,
    IDeviceRepository devices,
    ISettingsRepository settings,
    ISecretProtector secrets,
    IAuditRepository audit,
    IUserSession session,
    IConfigurationChangeNotifier notifier,
    TimeProvider clock,
    Core.Licensing.ILicenseProvider? licenses = null)
{
    private static readonly JsonSerializerOptions SmtpJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public bool CanEdit => session.Can(Permission.ManageAlarms);

    public Task<IReadOnlyList<AlarmDefinition>> ListAlarmsAsync(CancellationToken ct = default) => alarms.ListAsync(ct);

    public Task<IReadOnlyList<NotificationGroup>> ListGroupsAsync(CancellationToken ct = default) => groups.ListAsync(ct);

    public async Task<Result<AlarmDefinition>> SaveAlarmAsync(AlarmDefinition alarm, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return Result<AlarmDefinition>.Failure(auth.Errors);
        }

        if (await Licensing.LicenseGuard.FeatureAsync(licenses, Core.Licensing.LicenseFeature.Alarms, ct) is { } licenseError)
        {
            return Result<AlarmDefinition>.Failure(licenseError);
        }

        alarm.Name = alarm.Name?.Trim() ?? string.Empty;
        alarm.Description = string.IsNullOrWhiteSpace(alarm.Description) ? null : alarm.Description.Trim();
        alarm.Message = string.IsNullOrWhiteSpace(alarm.Message) ? null : alarm.Message.Trim();
        alarm.Subject = string.IsNullOrWhiteSpace(alarm.Subject) ? null : alarm.Subject.Trim();
        if (!AlarmDefinition.UsesVariable(alarm.Kind))
        {
            alarm.VariableId = null;
        }

        if (alarm.Kind != AlarmKind.CommunicationLoss)
        {
            alarm.DeviceId = null;
        }

        if (!AlarmDefinition.UsesLimit(alarm.Kind))
        {
            alarm.Limit = null;
        }

        if (!AlarmDefinition.UsesHysteresis(alarm.Kind))
        {
            alarm.Hysteresis = 0;
        }

        var errors = alarm.Validate().ToList();
        var existing = await alarms.GetAsync(alarm.Id, ct);
        if (alarm.Name.Length > 0 && await alarms.NameExistsAsync(alarm.Name, existing is null ? null : alarm.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(AlarmDefinition.Name), $"Já existe um alarme chamado \"{alarm.Name}\"."));
        }

        if (alarm.VariableId is { } variableId && await variables.GetAsync(variableId, ct) is null)
        {
            errors.Add(Error.Validation(nameof(AlarmDefinition.VariableId), "A variável escolhida não existe mais."));
        }

        if (alarm.DeviceId is { } deviceId && await devices.GetAsync(deviceId, ct) is null)
        {
            errors.Add(Error.Validation(nameof(AlarmDefinition.DeviceId), "O dispositivo escolhido não existe mais."));
        }

        if (alarm.NotificationGroupId is { } groupId && await groups.GetAsync(groupId, ct) is null)
        {
            errors.Add(Error.Validation(nameof(AlarmDefinition.NotificationGroupId), "O grupo de notificação escolhido não existe mais."));
        }

        if (errors.Count > 0)
        {
            return Result<AlarmDefinition>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        alarm.UpdatedAt = now;
        if (existing is null)
        {
            alarm.CreatedAt = now;
            await alarms.AddAsync(alarm, ct);
        }
        else
        {
            alarm.CreatedAt = existing.CreatedAt;
            await alarms.UpdateAsync(alarm, ct);
        }

        await AuditAsync(existing is null ? "Criar alarme" : "Alterar alarme", "Alarme", alarm.Id,
            $"{alarm.Name} · {AlarmDefinition.KindName(alarm.Kind)} {alarm.DescribeCondition()} · {AlarmDefinition.PriorityName(alarm.Priority)}{(alarm.Enabled ? string.Empty : " · desativado")}", ct);
        notifier.Notify(ConfigurationChangeKind.AlarmsChanged, alarm.Id);
        return alarm;
    }

    public async Task<Result> DeleteAlarmAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return auth;
        }

        if (await alarms.GetAsync(id, ct) is not { } alarm)
        {
            return Error.NotFound("alarm.notFound", "Alarme não encontrado.");
        }

        await alarms.DeleteAsync(id, ct);
        await AuditAsync("Excluir alarme", "Alarme", id, alarm.Name, ct);
        notifier.Notify(ConfigurationChangeKind.AlarmsChanged, id);
        return Result.Success();
    }

    public async Task<Result<NotificationGroup>> SaveGroupAsync(NotificationGroup group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return Result<NotificationGroup>.Failure(auth.Errors);
        }

        group.Name = group.Name?.Trim() ?? string.Empty;
        group.Recipients = [.. group.Recipients.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        var errors = group.Validate().ToList();
        var existing = await groups.GetAsync(group.Id, ct);
        if (group.Name.Length > 0 && await groups.NameExistsAsync(group.Name, existing is null ? null : group.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(NotificationGroup.Name), $"Já existe um grupo chamado \"{group.Name}\"."));
        }

        if (errors.Count > 0)
        {
            return Result<NotificationGroup>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        group.UpdatedAt = now;
        if (existing is null)
        {
            group.CreatedAt = now;
            await groups.AddAsync(group, ct);
        }
        else
        {
            group.CreatedAt = existing.CreatedAt;
            await groups.UpdateAsync(group, ct);
        }

        // Endereços não vão para a auditoria por extenso: só a quantidade.
        await AuditAsync(existing is null ? "Criar grupo de notificação" : "Alterar grupo de notificação", "Notificação", group.Id, $"{group.Name} · {group.Recipients.Count} destinatário(s)", ct);
        notifier.Notify(ConfigurationChangeKind.AlarmsChanged, group.Id);
        return group;
    }

    public async Task<Result> DeleteGroupAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return auth;
        }

        if (await groups.GetAsync(id, ct) is not { } group)
        {
            return Error.NotFound("group.notFound", "Grupo não encontrado.");
        }

        var users = (await alarms.ListAsync(ct)).Where(a => a.NotificationGroupId == id).Select(a => a.Name).ToList();
        if (users.Count > 0)
        {
            return Error.Conflict("group", $"O grupo é usado por {users.Count} alarme(s): {string.Join(", ", users.Take(5))}{(users.Count > 5 ? "…" : string.Empty)}. Troque o grupo desses alarmes antes de excluir.");
        }

        await groups.DeleteAsync(id, ct);
        await AuditAsync("Excluir grupo de notificação", "Notificação", id, group.Name, ct);
        notifier.Notify(ConfigurationChangeKind.AlarmsChanged, id);
        return Result.Success();
    }

    /// <summary>Configurações SMTP salvas. A senha nunca sai daqui: só a indicação de que existe.</summary>
    public async Task<SmtpSettings> GetSmtpAsync(CancellationToken ct = default)
    {
        var json = await settings.GetAsync(SmtpSettings.SettingsKey, ct);
        return string.IsNullOrWhiteSpace(json) ? new SmtpSettings() : JsonSerializer.Deserialize<SmtpSettings>(json, SmtpJsonOptions) ?? new SmtpSettings();
    }

    public async Task<Result<SmtpSettings>> SaveSmtpAsync(SmtpSettings smtp, SecretUpdate password, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(smtp);
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return Result<SmtpSettings>.Failure(auth.Errors);
        }

        smtp.Host = smtp.Host?.Trim() ?? string.Empty;
        smtp.FromAddress = smtp.FromAddress?.Trim() ?? string.Empty;
        smtp.User = string.IsNullOrWhiteSpace(smtp.User) ? null : smtp.User.Trim();
        smtp.FromName = string.IsNullOrWhiteSpace(smtp.FromName) ? null : MessageTemplate.SingleLine(smtp.FromName);
        var errors = smtp.Validate().ToList();
        if (errors.Count > 0)
        {
            return Result<SmtpSettings>.Failure(errors);
        }

        var current = await GetSmtpAsync(ct);
        smtp.ProtectedPassword = password.Action switch
        {
            SecretAction.Clear => null,
            SecretAction.Set when !string.IsNullOrEmpty(password.Value) => secrets.Protect(password.Value),
            SecretAction.Set => null,
            _ => current.ProtectedPassword,
        };
        await settings.SetAsync(SmtpSettings.SettingsKey, JsonSerializer.Serialize(smtp, SmtpJsonOptions), ct);
        await AuditAsync("Alterar SMTP", "Notificação", Guid.Empty,
            $"{(smtp.Enabled ? "ativo" : "desativado")} · {smtp.Host}:{smtp.Port} · {smtp.Security} · senha {(password.Action == SecretAction.Set ? "alterada" : password.Action == SecretAction.Clear ? "removida" : "mantida")}", ct);
        return smtp;
    }

    private Task AuditAsync(string action, string entity, Guid id, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, entity, id.ToString(), details), ct);
}

/// <summary>Operação dos alarmes: lista, reconhecimento (com permissão e auditoria), histórico e notificações.</summary>
public sealed class AlarmOperationsService(IAlarmRuntime runtime, IAuditRepository audit, IUserSession session, TimeProvider clock)
{
    public bool CanAcknowledge => session.Can(Permission.AcknowledgeAlarms);

    public bool CanManage => session.Can(Permission.ManageAlarms);

    public Task<AlarmSummary> GetSummaryAsync(CancellationToken ct = default) => runtime.GetSummaryAsync(ct);

    public Task<IReadOnlyList<ActiveAlarm>> GetActiveAsync(CancellationToken ct = default) => runtime.GetActiveAsync(ct);

    public Task<AlarmEventPage> QueryEventsAsync(AlarmEventQuery query, CancellationToken ct = default) => runtime.QueryEventsAsync(query, ct);

    public Task<IReadOnlyList<NotificationRecord>> GetNotificationsAsync(int max, CancellationToken ct = default) => runtime.GetNotificationsAsync(max, ct);

    public async Task<Result<AlarmOperationResult>> AcknowledgeAsync(Guid? alarmId, string? comment, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.AcknowledgeAlarms);
        if (auth.IsFailure)
        {
            return Result<AlarmOperationResult>.Failure(auth.Errors);
        }

        if (comment is { Length: > 500 })
        {
            return Error.Validation("comment", "O comentário pode ter até 500 caracteres.");
        }

        var user = session.Current!.UserName;
        var result = await runtime.AcknowledgeAsync(alarmId, user, comment, ct);
        if (result.Success)
        {
            await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), user, alarmId is null ? "Reconhecer todos os alarmes" : "Reconhecer alarme", "Alarme", alarmId?.ToString() ?? "*", result.Message), ct);
        }

        return result;
    }

    public async Task<Result<AlarmOperationResult>> SendTestEmailAsync(string recipient, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return Result<AlarmOperationResult>.Failure(auth.Errors);
        }

        return await runtime.SendTestEmailAsync(recipient?.Trim() ?? string.Empty, session.Current!.UserName, ct);
    }

    public async Task<Result<AlarmOperationResult>> RetryFailedAsync(CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageAlarms);
        if (auth.IsFailure)
        {
            return Result<AlarmOperationResult>.Failure(auth.Errors);
        }

        return await runtime.RetryFailedNotificationsAsync(session.Current!.UserName, ct);
    }
}
