namespace CodeControl.Infrastructure.Paths;

/// <summary>
/// Diretórios do produto, separados por finalidade (configurações, históricos, buffer, logs, backups).
/// Padrão no Windows: %ProgramData%\CodeControl\DataHub, compartilhado entre a interface e o futuro
/// Windows Service. Pode ser trocado pela variável de ambiente CODECONTROL_DATAHUB_HOME ou pelo argumento --data-dir.
/// </summary>
public sealed class AppPaths
{
    public const string EnvironmentVariable = "CODECONTROL_DATAHUB_HOME";

    public AppPaths(string root)
    {
        Root = Path.GetFullPath(root);
        Config = Path.Combine(Root, "config");
        History = Path.Combine(Root, "history");
        Buffer = Path.Combine(Root, "buffer");
        Logs = Path.Combine(Root, "logs");
        Backups = Path.Combine(Root, "backups");
        Alarms = Path.Combine(Root, "alarms");
        Reports = Path.Combine(Root, "reports");
    }

    public string Root { get; }

    public string Config { get; }

    public string History { get; }

    public string Buffer { get; }

    public string Logs { get; }

    public string Backups { get; }

    /// <summary>Eventos de alarme e fila de notificações (events.db).</summary>
    public string Alarms { get; }

    /// <summary>Relatórios programados gerados (subpastas ano/mês) e reports.db.</summary>
    public string Reports { get; }

    public string ConfigDatabase => Path.Combine(Config, "config.db");

    public static AppPaths Resolve(string[]? args = null)
    {
        var fromArgs = args is null ? null : ReadArgument(args, "--data-dir");
        var root = fromArgs
                   ?? Environment.GetEnvironmentVariable(EnvironmentVariable)
                   ?? DefaultRoot();
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        return paths;
    }

    public void EnsureCreated()
    {
        foreach (var dir in new[] { Root, Config, History, Buffer, Logs, Backups, Alarms, Reports })
        {
            Directory.CreateDirectory(dir);
        }
    }

    /// <summary>Soma do tamanho dos arquivos do diretório de dados, em bytes.</summary>
    public long MeasureUsedBytes()
    {
        try
        {
            return new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string DefaultRoot()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidate = Path.Combine(common, "CodeControl", "DataHub");
        if (OperatingSystem.IsWindows() && CanWrite(candidate))
        {
            return candidate;
        }

        // Linux/gateways ou ProgramData sem permissão: diretório do usuário.
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodeControl", "DataHub");
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadArgument(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(name.Length + 1)..];
            }
        }

        return null;
    }
}
