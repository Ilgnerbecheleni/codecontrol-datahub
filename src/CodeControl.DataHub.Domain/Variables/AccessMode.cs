namespace CodeControl.DataHub.Domain.Variables;

public enum AccessMode
{
    Read,
    Write,
    ReadWrite,
}

public static class AccessModeExtensions
{
    public static bool CanRead(this AccessMode mode) => mode is AccessMode.Read or AccessMode.ReadWrite;

    public static bool CanWrite(this AccessMode mode) => mode is AccessMode.Write or AccessMode.ReadWrite;
}
