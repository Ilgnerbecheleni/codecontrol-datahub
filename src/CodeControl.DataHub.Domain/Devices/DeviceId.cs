namespace CodeControl.DataHub.Domain.Devices;

/// <summary>Id fortemente tipado: o compilador impede trocar um DeviceId por um VariableId.</summary>
public readonly record struct DeviceId(Guid Value)
{
    /// <summary>GUID v7 é ordenado por tempo, o que favorece índices no banco.</summary>
    public static DeviceId New() => new(Guid.CreateVersion7());

    public override string ToString() => Value.ToString();
}
