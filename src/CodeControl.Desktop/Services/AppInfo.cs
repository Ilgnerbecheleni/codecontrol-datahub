using System.Reflection;

namespace CodeControl.Desktop.Services;

public static class AppInfo
{
    public const string ProductName = "CodeControl DataHub";
    public const string Manufacturer = "CodeControl";

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";
}
