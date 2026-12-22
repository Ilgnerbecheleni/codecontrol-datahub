using System.Globalization;
using CodeControl.Application.Security;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Common;
using CodeControl.Core.Users;
using CodeControl.Core.Values;

namespace CodeControl.Application.Values;

/// <summary>
/// Escrita controlada de valores no equipamento: exige a permissão <see cref="Permission.WriteValues"/>,
/// variável com escrita liberada e grava a auditoria (tentativas recusadas pelo equipamento também).
/// O motor confere de novo se a variável aceita escrita antes de enviar.
/// </summary>
public sealed class ValueWriteService(
    IVariableRepository variables,
    IAuditRepository audit,
    IUserSession session,
    IRuntimeClient runtime,
    TimeProvider clock)
{
    public async Task<Result<WriteValueResult>> WriteAsync(Guid variableId, VariableValue value, string? previousValue, CancellationToken ct = default)
    {
        var auth = session.Require(Permission.WriteValues);
        if (auth.IsFailure)
        {
            return Result<WriteValueResult>.Failure(auth.Errors);
        }

        var variable = await variables.GetAsync(variableId, ct);
        if (variable is null)
        {
            return Error.NotFound("variable.notFound", "Variável não encontrada. Ela pode ter sido excluída.");
        }

        if (!variable.AllowWrite)
        {
            return Error.Forbidden($"A variável '{variable.Name}' é somente leitura. Libere a escrita no cadastro antes de gravar valores.");
        }

        var user = session.Current?.UserName ?? "?";
        var result = await runtime.WriteValueAsync(variableId, value, user, ct);
        var details = string.Create(
            CultureInfo.InvariantCulture,
            $"{variable.Name}: {previousValue ?? "—"} → {value} · {(result.Success ? "gravado" : "falhou: " + result.Message)}");
        await audit.AddAsync(new AuditEntry(clock.GetUtcNow(), user, "Escrever valor", "Variável", variable.Id.ToString(), details), ct);
        return result;
    }
}
