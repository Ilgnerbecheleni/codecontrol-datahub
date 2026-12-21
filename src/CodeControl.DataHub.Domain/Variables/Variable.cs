using CodeControl.DataHub.Domain.Common;

namespace CodeControl.DataHub.Domain.Variables;

/// <summary>
/// Uma variável de um device. Só é criada e alterada através do <see cref="Devices.Device"/>
/// (construtor e mutadores internos), para que as regras do agregado não sejam contornadas.
/// </summary>
public sealed class Variable : Entity<VariableId>
{
    private Variable(VariableId id, VariableDefinition definition)
    {
        Id = id;
        Name = definition.Name.Trim();
        Unit = string.IsNullOrWhiteSpace(definition.Unit) ? null : definition.Unit.Trim();
        DataType = definition.DataType;
        Address = definition.Address;
        Access = definition.Access;
        Scaling = definition.Scaling ?? Scaling.Identity;
    }

    /// <summary>Usado só pelo EF Core ao materializar do banco.</summary>
    private Variable()
    {
        Name = null!;
        Address = null!;
        Scaling = null!;
    }

    public string Name { get; private set; }

    public string? Unit { get; private set; }

    public DataType DataType { get; private set; }

    public VariableAddress Address { get; private set; }

    public AccessMode Access { get; private set; }

    public Scaling Scaling { get; private set; }

    internal static Variable Create(VariableId id, VariableDefinition definition) => new(id, definition);

    internal void Apply(VariableDefinition definition)
    {
        Name = definition.Name.Trim();
        Unit = string.IsNullOrWhiteSpace(definition.Unit) ? null : definition.Unit.Trim();
        DataType = definition.DataType;
        Address = definition.Address;
        Access = definition.Access;
        Scaling = definition.Scaling ?? Scaling.Identity;
    }

    internal VariableDefinition ToDefinition() => new(Name, Unit, DataType, Address, Access, Scaling);
}
