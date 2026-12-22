using System.Globalization;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Security;

/// <summary>Política de sessão: bloqueio por inatividade (seção 24). Guardada na tabela Settings.</summary>
public sealed class SecurityPolicyService(ISettingsRepository settings, IAuditRepository audit, IUserSession session, TimeProvider clock)
{
    public const string InactivityKey = "security.inactivityMinutes";
    public const int DefaultInactivityMinutes = 15;
    public const int MaxInactivityMinutes = 480;

    public event EventHandler? Changed;

    /// <summary>Minutos sem uso até bloquear a sessão; 0 = nunca bloquear.</summary>
    public async Task<int> GetInactivityMinutesAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(InactivityKey, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes is >= 0 and <= MaxInactivityMinutes
            ? minutes
            : DefaultInactivityMinutes;

    public async Task<Result> SetInactivityMinutesAsync(int minutes, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageUsers);
        if (auth.IsFailure)
        {
            return auth;
        }

        if (minutes is < 0 or > MaxInactivityMinutes)
        {
            return Error.Validation("Inactivity", $"Informe de 0 a {MaxInactivityMinutes} minutos (0 desliga o bloqueio).");
        }

        var before = await GetInactivityMinutesAsync(ct);
        await settings.SetAsync(InactivityKey, minutes.ToString(CultureInfo.InvariantCulture), ct);
        await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, "Alterar bloqueio por inatividade", "Segurança", null,
            string.Create(CultureInfo.InvariantCulture, $"{before} → {minutes} min")), ct);
        Changed?.Invoke(this, EventArgs.Empty);
        return Result.Success();
    }
}
