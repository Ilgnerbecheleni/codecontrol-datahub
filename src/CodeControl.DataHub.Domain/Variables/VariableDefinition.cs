namespace CodeControl.DataHub.Domain.Variables;

/// <summary>Dados para criar ou alterar uma variável. Quem valida é o <see cref="Devices.Device"/>.</summary>
public sealed record VariableDefinition(
    string Name,
    string? Unit,
    DataType DataType,
    VariableAddress Address,
    AccessMode Access = AccessMode.Read,
    Scaling? Scaling = null);
