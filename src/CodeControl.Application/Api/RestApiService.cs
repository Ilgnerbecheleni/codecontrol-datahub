using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Api;
using CodeControl.Core.Common;
using CodeControl.Core.Users;

namespace CodeControl.Application.Api;

/// <summary>Configuração da API REST: exige "Configurações gerais", é auditada e nunca grava o token em claro.</summary>
public sealed class RestApiService(ISettingsRepository settings, IAuditRepository audit, IUserSession session, TimeProvider clock)
{
    public async Task<RestApiSettings> GetAsync(CancellationToken ct = default)
    {
        try
        {
            return RestApiSettings.Read(await settings.GetAsync(RestApiSettings.SettingsKey, ct));
        }
        catch (System.Text.Json.JsonException)
        {
            return new RestApiSettings();
        }
    }

    /// <summary>Liga/desliga, porta e alcance. O token não muda aqui.</summary>
    public async Task<Result<RestApiSettings>> SaveAsync(bool enabled, int port, bool allowRemote, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            return Result<RestApiSettings>.Failure(auth.Errors);
        }

        var current = await GetAsync(ct);
        var updated = current with { Enabled = enabled, Port = port, AllowRemote = allowRemote };
        var errors = updated.Validate().ToList();
        if (errors.Count > 0)
        {
            return Result<RestApiSettings>.Failure(errors);
        }

        await settings.SetAsync(RestApiSettings.SettingsKey, updated.Write(), ct);
        await AuditAsync("Configurar API REST", $"{(enabled ? "Ligada" : "Desligada")} · porta {port} · {(allowRemote ? "rede" : "só este computador")}", ct);
        return Result<RestApiSettings>.Success(updated);
    }

    /// <summary>Gera um token novo (o anterior deixa de valer). O texto é devolvido uma única vez.</summary>
    public async Task<Result<string>> GenerateTokenAsync(CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            return Result<string>.Failure(auth.Errors);
        }

        var token = RestApiSettings.GenerateToken();
        var current = await GetAsync(ct);
        var updated = current with { TokenHash = RestApiSettings.Hash(token), TokenHint = token[^4..], TokenCreatedAt = clock.GetUtcNow() };
        await settings.SetAsync(RestApiSettings.SettingsKey, updated.Write(), ct);
        await AuditAsync(current.HasToken ? "Trocar token da API REST" : "Gerar token da API REST", $"Final …{updated.TokenHint}", ct);
        return Result<string>.Success(token);
    }

    private Task AuditAsync(string action, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName ?? "sistema", action, "API REST", null, details), ct);
}
