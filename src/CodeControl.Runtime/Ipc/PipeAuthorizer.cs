using System.Collections.Concurrent;
using CodeControl.Contracts;
using CodeControl.Contracts.Ipc;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Users;

namespace CodeControl.Runtime.Ipc;

/// <summary>
/// Confere no serviço a permissão de cada comando que altera algo (seção 24: "as permissões deverão ser
/// verificadas também no serviço"). O usuário informado pela interface precisa existir no cadastro, estar ativo e
/// ter a permissão — mesmo que alguém fale direto com o pipe sem passar pela interface.
/// </summary>
/// <remarks>
/// O pipe só aceita usuários autenticados do Windows nesta máquina; o nome do usuário do DataHub não é
/// comprovado por senha aqui (o login acontece na interface). Comandos só de leitura não exigem permissão.
/// </remarks>
public sealed class PipeAuthorizer(IUserRepository? users, IUserGroupRepository? groups, TimeProvider clock)
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlySet<Permission>? Permissions)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Permissão exigida pelo comando; nulo = leitura, liberado.</summary>
    public static Permission? Required(RuntimeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Command switch
        {
            RuntimeCommand.Start or RuntimeCommand.Pause or RuntimeCommand.Stop => Permission.ControlAcquisition,
            RuntimeCommand.Write => Permission.WriteValues,
            RuntimeCommand.TestConnection => Permission.ManageDevices,
            RuntimeCommand.Mqtt => request.Mqtt?.Operation switch
            {
                MqttOperation.Publish => Permission.WriteValues,
                MqttOperation.DisconnectClient => Permission.ManageMqtt,
                _ => null,
            },
            RuntimeCommand.Storage => request.Storage?.Operation switch
            {
                StorageOperation.ApplyStructure or StorageOperation.Cleanup or StorageOperation.Compact or StorageOperation.TestDatabaseSettings => Permission.ManageStorage,
                _ => null,
            },
            RuntimeCommand.License => request.License?.Operation == LicenseOperation.Activate ? Permission.ManageSettings : null,
            RuntimeCommand.Reports => request.Reports?.Operation == ReportOperation.RunNow ? Permission.ExportData : null,
            RuntimeCommand.Alarms => request.Alarms?.Operation switch
            {
                AlarmOperation.Acknowledge => Permission.AcknowledgeAlarms,
                AlarmOperation.TestEmail or AlarmOperation.RetryNotifications => Permission.ManageAlarms,
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>Nulo se autorizado; senão a mensagem de recusa.</summary>
    public async Task<string?> CheckAsync(RuntimeRequest request, CancellationToken ct)
    {
        if (Required(request) is not { } permission || users is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(request.User))
        {
            return "Comando recusado pelo serviço: nenhum usuário do DataHub informado. Faça login na interface.";
        }

        var permissions = await PermissionsOfAsync(request.User, ct).ConfigureAwait(false);
        if (permissions is null)
        {
            return $"Comando recusado pelo serviço: o usuário \"{request.User}\" não existe ou está desativado.";
        }

        return permissions.Contains(permission) ? null : $"Comando recusado pelo serviço: \"{request.User}\" não tem a permissão \"{permission.DisplayName()}\".";
    }

    private async Task<IReadOnlySet<Permission>?> PermissionsOfAsync(string userName, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_cache.TryGetValue(userName, out var cached) && now - cached.At < CacheTime)
        {
            return cached.Permissions;
        }

        var user = await users!.GetByUserNameAsync(userName, ct).ConfigureAwait(false);
        IReadOnlySet<Permission>? permissions = null;
        if (user is { Active: true })
        {
            var group = user.GroupId is { } id && groups is not null ? await groups.GetAsync(id, ct).ConfigureAwait(false) : null;
            permissions = RolePermissions.Effective(user, group);
        }

        _cache[userName] = (now, permissions);
        return permissions;
    }
}
