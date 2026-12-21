namespace CodeControl.DataHub.Domain.Variables;

public readonly record struct VariableId(Guid Value)
{
    public static VariableId New() => new(Guid.CreateVersion7());

    public override string ToString() => Value.ToString();
}
