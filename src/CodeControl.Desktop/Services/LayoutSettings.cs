using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CodeControl.Desktop.Services;

/// <summary>Layout da interface por usuário do Windows (posição da janela, painéis, abas abertas e tema).</summary>
public sealed class LayoutSettings
{
    public double? Left { get; set; }

    public double? Top { get; set; }

    public double Width { get; set; } = 1440;

    public double Height { get; set; } = 900;

    public bool Maximized { get; set; } = true;

    public bool SidebarCollapsed { get; set; }

    public bool LogPanelVisible { get; set; } = true;

    public double LogPanelHeight { get; set; } = 180;

    public AppTheme Theme { get; set; } = AppTheme.Dark;

    public List<string> OpenDocuments { get; set; } = ["overview"];

    public string? SelectedDocument { get; set; } = "overview";

    public string? LastUserName { get; set; }
}

public sealed partial class LayoutStore(ILogger<LayoutStore> logger, string filePath)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>O layout é preferência do usuário do Windows (não da máquina), por isso fica em LocalAppData.</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodeControl", "DataHub", "layout.json");

    private readonly string _path = filePath;

    public LayoutSettings Current { get; private set; } = new();

    public string FilePath => _path;

    public LayoutSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                Current = JsonSerializer.Deserialize<LayoutSettings>(File.ReadAllText(_path), Json) ?? new LayoutSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Layout corrompido não pode impedir o uso: registra e volta ao padrão.
            LogLoadFailed(logger, ex, _path);
            Current = new LayoutSettings();
        }

        return Current;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(Current, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(logger, ex, _path);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Não foi possível ler o layout salvo em {Path}. Usando o padrão.")]
    private static partial void LogLoadFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Não foi possível salvar o layout em {Path}.")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex, string path);
}
