using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Dashboards;
using CodeControl.Core.Users;

namespace CodeControl.Application.Dashboards;

/// <summary>Imagens dos dashboards, copiadas para a pasta de dados (o dashboard guarda só o nome gerado, nunca um caminho).</summary>
public interface IDashboardImageStore
{
    /// <summary>Confere tipo (PNG ou JPEG pelo conteúdo) e tamanho, copia e devolve o nome do arquivo guardado.</summary>
    Task<Result<string>> ImportAsync(string sourcePath, CancellationToken ct = default);

    /// <summary>Caminho completo de uma imagem guardada, ou null se o nome for inválido ou o arquivo não existir.</summary>
    string? Resolve(string? fileName);
}

/// <summary>
/// Cadastro de dashboards (seção 21). Visualizar exige só estar autenticado; criar, alterar e excluir exigem
/// permissão de configuração e ficam na auditoria. Dashboards não mexem na aquisição: o motor não é recarregado.
/// </summary>
public sealed class DashboardService(
    IDashboardRepository dashboards,
    IVariableRepository variables,
    IDeviceRepository devices,
    IAuditRepository audit,
    IUserSession session,
    TimeProvider clock)
{
    /// <summary>Algum dashboard foi criado, alterado ou excluído (as telas abertas recarregam a lista).</summary>
    public event EventHandler? Changed;

    public Task<IReadOnlyList<Dashboard>> ListAsync(CancellationToken ct = default) => dashboards.ListAsync(ct);

    public Task<Dashboard?> GetAsync(Guid id, CancellationToken ct = default) => dashboards.GetAsync(id, ct);

    public bool CanEdit => session.Current is { } user && RolePermissions.Has(user.Role, Permission.ManageSettings);

    public async Task<Result<Dashboard>> SaveAsync(Dashboard dashboard, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dashboard);
        var auth = session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            return Result<Dashboard>.Failure(auth.Errors);
        }

        dashboard.Name = dashboard.Name?.Trim() ?? string.Empty;
        foreach (var widget in dashboard.Widgets)
        {
            widget.Title = widget.Title?.Trim() ?? string.Empty;
            widget.Unit = string.IsNullOrWhiteSpace(widget.Unit) ? null : widget.Unit.Trim();
            widget.VariableIds = [.. widget.VariableIds.Distinct()];
        }

        var errors = dashboard.Validate().ToList();
        var existing = await dashboards.GetAsync(dashboard.Id, ct);
        if (dashboard.Name.Length > 0 && await dashboards.NameExistsAsync(dashboard.Name, existing is null ? null : dashboard.Id, ct))
        {
            errors.Add(Error.Conflict(nameof(Dashboard.Name), $"Já existe um dashboard chamado \"{dashboard.Name}\"."));
        }

        var knownVariables = (await variables.ListAsync(ct)).Select(v => v.Id).ToHashSet();
        var knownDevices = (await devices.ListAsync(ct)).Select(d => d.Id).ToHashSet();
        foreach (var widget in dashboard.Widgets)
        {
            var label = string.IsNullOrWhiteSpace(widget.Title) ? "sem título" : widget.Title;
            if ((widget.VariableId is { } v && !knownVariables.Contains(v)) || widget.VariableIds.Any(id => !knownVariables.Contains(id)))
            {
                errors.Add(Error.Validation(nameof(Dashboard.Widgets), $"O componente \"{label}\" usa uma variável que não existe mais."));
            }

            if (widget.DeviceId is { } d && !knownDevices.Contains(d))
            {
                errors.Add(Error.Validation(nameof(Dashboard.Widgets), $"O componente \"{label}\" usa um dispositivo que não existe mais."));
            }
        }

        if (errors.Count > 0)
        {
            return Result<Dashboard>.Failure(errors);
        }

        var now = clock.GetUtcNow();
        dashboard.UpdatedAt = now;
        if (existing is null)
        {
            dashboard.CreatedAt = now;
            if (dashboard.SortOrder == 0)
            {
                var all = await dashboards.ListAsync(ct);
                dashboard.SortOrder = all.Count == 0 ? 1 : all.Max(x => x.SortOrder) + 1;
            }

            await dashboards.AddAsync(dashboard, ct);
        }
        else
        {
            dashboard.CreatedAt = existing.CreatedAt;
            await dashboards.UpdateAsync(dashboard, ct);
        }

        await AuditAsync(existing is null ? "Criar dashboard" : "Alterar dashboard", dashboard.Id, $"{dashboard.Name} · {dashboard.Widgets.Count} componente(s)", ct);
        Changed?.Invoke(this, EventArgs.Empty);
        return dashboard;
    }

    public async Task<Result<Dashboard>> DuplicateAsync(Guid id, CancellationToken ct = default)
    {
        var source = await dashboards.GetAsync(id, ct);
        if (source is null)
        {
            return Error.NotFound("dashboard.notFound", "Dashboard não encontrado.");
        }

        var all = await dashboards.ListAsync(ct);
        var name = $"{source.Name} (cópia)";
        for (var i = 2; all.Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
        {
            name = $"{source.Name} (cópia {i})";
        }

        if (name.Length > Dashboard.MaxNameLength)
        {
            name = name[..Dashboard.MaxNameLength];
        }

        var copy = new Dashboard
        {
            Name = name,
            CanvasWidth = source.CanvasWidth,
            CanvasHeight = source.CanvasHeight,
            IncludeInRotation = source.IncludeInRotation,
            Widgets = [.. source.Widgets.Select(w =>
            {
                var c = w.Clone();
                c.X = w.X;
                c.Y = w.Y;
                return c;
            })],
        };
        return await SaveAsync(copy, ct);
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            return auth;
        }

        var dashboard = await dashboards.GetAsync(id, ct);
        if (dashboard is null)
        {
            return Error.NotFound("dashboard.notFound", "Dashboard não encontrado.");
        }

        await dashboards.DeleteAsync(id, ct);
        await AuditAsync("Excluir dashboard", id, dashboard.Name, ct);
        Changed?.Invoke(this, EventArgs.Empty);
        return Result.Success();
    }

    private Task AuditAsync(string action, Guid id, string details, CancellationToken ct) =>
        audit.AddAsync(new AuditEntry(clock.GetUtcNow(), session.Current?.UserName, action, "Dashboard", id.ToString(), details), ct);
}
