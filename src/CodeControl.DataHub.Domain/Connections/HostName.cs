namespace CodeControl.DataHub.Domain.Connections;

internal static class HostName
{
    public static bool IsValid(string? host) =>
        !string.IsNullOrWhiteSpace(host) && Uri.CheckHostName(host.Trim()) != UriHostNameType.Unknown;
}
