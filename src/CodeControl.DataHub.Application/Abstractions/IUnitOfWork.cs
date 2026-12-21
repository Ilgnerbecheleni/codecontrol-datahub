namespace CodeControl.DataHub.Application.Abstractions;

/// <summary>Confirma as alterações de um caso de uso numa única transação.</summary>
public interface IUnitOfWork
{
    Task SaveChangesAsync(CancellationToken ct);
}
