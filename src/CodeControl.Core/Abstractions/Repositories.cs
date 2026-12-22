using CodeControl.Core.Devices;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Users;
using CodeControl.Core.Variables;

namespace CodeControl.Core.Abstractions;

// Portas (interfaces) do domínio. A implementação fica em CodeControl.Storage (SQLite + Dapper).
// Assim o Core não depende de banco nenhum: é o "D" do SOLID (inversão de dependência).

public interface IDeviceRepository
{
    Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default);

    Task<Device?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Device device, CancellationToken ct = default);

    Task UpdateAsync(Device device, CancellationToken ct = default);

    /// <summary>Remove o dispositivo e suas variáveis numa única transação.</summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IVariableRepository
{
    Task<IReadOnlyList<Variable>> ListAsync(CancellationToken ct = default);

    Task<IReadOnlyList<Variable>> ListByDeviceAsync(Guid deviceId, CancellationToken ct = default);

    Task<Variable?> GetAsync(Guid id, CancellationToken ct = default);

    Task<int> CountByDeviceAsync(Guid deviceId, CancellationToken ct = default);

    Task<bool> NameExistsAsync(Guid deviceId, string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Variable variable, CancellationToken ct = default);

    Task AddRangeAsync(IReadOnlyList<Variable> variables, CancellationToken ct = default);

    Task UpdateAsync(Variable variable, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IUserRepository
{
    Task<int> CountAsync(CancellationToken ct = default);

    Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default);

    Task<User?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> UserNameExistsAsync(string userName, Guid? exceptId, CancellationToken ct = default);

    Task<int> CountInGroupAsync(Guid groupId, CancellationToken ct = default);

    Task<IReadOnlyList<User>> ListAsync(CancellationToken ct = default);

    Task AddAsync(User user, CancellationToken ct = default);

    Task UpdateAsync(User user, CancellationToken ct = default);
}

public sealed record AuditEntry(
    DateTimeOffset Timestamp,
    string? UserName,
    string Action,
    string EntityType,
    string? EntityId,
    string? Details);

public interface IAuditRepository
{
    Task AddAsync(AuditEntry entry, CancellationToken ct = default);

    Task<IReadOnlyList<AuditEntry>> ListRecentAsync(int limit, CancellationToken ct = default);
}

public sealed record AccessLogEntry(DateTimeOffset Timestamp, string UserName, bool Success, string? Reason, string? Machine);

public interface IAccessLogRepository
{
    Task AddAsync(AccessLogEntry entry, CancellationToken ct = default);

    Task<IReadOnlyList<AccessLogEntry>> ListRecentAsync(int limit, CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);

    Task SetAsync(string key, string value, CancellationToken ct = default);
}

public interface IPasswordHasher
{
    string Hash(string password);

    bool Verify(string password, string hash);
}

public interface IMqttConnectionRepository
{
    Task<IReadOnlyList<MqttConnection>> ListAsync(CancellationToken ct = default);

    Task<MqttConnection?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(MqttConnection connection, CancellationToken ct = default);

    Task UpdateAsync(MqttConnection connection, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IMqttPublicationRepository
{
    Task<IReadOnlyList<MqttPublication>> ListAsync(CancellationToken ct = default);

    Task<MqttPublication?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(MqttPublication publication, CancellationToken ct = default);

    Task UpdateAsync(MqttPublication publication, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

/// <summary>
/// Protege segredos que o sistema precisa recuperar (senhas de brokers externos, senha de certificados).
/// Diferente de <see cref="IPasswordHasher"/>, que só confere. Implementação: DPAPI no Windows.
/// </summary>
public interface ISecretProtector
{
    string Protect(string secret);

    /// <summary>Lança <see cref="System.Security.Cryptography.CryptographicException"/> se o valor não puder ser aberto nesta máquina.</summary>
    string Unprotect(string protectedSecret);
}

public interface IExternalDatabaseRepository
{
    Task<IReadOnlyList<Storage.ExternalDatabase>> ListAsync(CancellationToken ct = default);

    Task<Storage.ExternalDatabase?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Storage.ExternalDatabase database, CancellationToken ct = default);

    Task UpdateAsync(Storage.ExternalDatabase database, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IStorageTableRepository
{
    Task<IReadOnlyList<Storage.StorageTable>> ListAsync(CancellationToken ct = default);

    Task<Storage.StorageTable?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Storage.StorageTable table, CancellationToken ct = default);

    Task UpdateAsync(Storage.StorageTable table, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface ISchemaChangeRepository
{
    Task AddAsync(Storage.SchemaChange change, CancellationToken ct = default);

    Task<IReadOnlyList<Storage.SchemaChange>> ListRecentAsync(int limit, CancellationToken ct = default);
}

public interface IDashboardRepository
{
    Task<IReadOnlyList<Dashboards.Dashboard>> ListAsync(CancellationToken ct = default);

    Task<Dashboards.Dashboard?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Dashboards.Dashboard dashboard, CancellationToken ct = default);

    Task UpdateAsync(Dashboards.Dashboard dashboard, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IAlarmRepository
{
    Task<IReadOnlyList<Alarms.AlarmDefinition>> ListAsync(CancellationToken ct = default);

    Task<Alarms.AlarmDefinition?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Alarms.AlarmDefinition alarm, CancellationToken ct = default);

    Task UpdateAsync(Alarms.AlarmDefinition alarm, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface INotificationGroupRepository
{
    Task<IReadOnlyList<Alarms.NotificationGroup>> ListAsync(CancellationToken ct = default);

    Task<Alarms.NotificationGroup?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Alarms.NotificationGroup group, CancellationToken ct = default);

    Task UpdateAsync(Alarms.NotificationGroup group, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IUserGroupRepository
{
    Task<IReadOnlyList<UserGroup>> ListAsync(CancellationToken ct = default);

    Task<UserGroup?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(UserGroup group, CancellationToken ct = default);

    Task UpdateAsync(UserGroup group, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IReportRepository
{
    Task<IReadOnlyList<Reports.ReportDefinition>> ListAsync(CancellationToken ct = default);

    Task<Reports.ReportDefinition?> GetAsync(Guid id, CancellationToken ct = default);

    Task<bool> NameExistsAsync(string name, Guid? exceptId, CancellationToken ct = default);

    Task AddAsync(Reports.ReportDefinition report, CancellationToken ct = default);

    Task UpdateAsync(Reports.ReportDefinition report, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}
