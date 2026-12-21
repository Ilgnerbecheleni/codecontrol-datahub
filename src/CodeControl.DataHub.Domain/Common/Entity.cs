namespace CodeControl.DataHub.Domain.Common;

/// <summary>Entidade: identidade estável, igualdade por Id e não por valor.</summary>
public abstract class Entity<TId>
    where TId : struct
{
    public TId Id { get; protected init; }

    public override bool Equals(object? obj) =>
        obj is Entity<TId> other && GetType() == other.GetType() && Id.Equals(other.Id);

    public override int GetHashCode() => HashCode.Combine(GetType(), Id);
}
