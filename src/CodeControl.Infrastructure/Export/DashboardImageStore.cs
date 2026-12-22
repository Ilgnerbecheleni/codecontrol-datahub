using CodeControl.Application.Dashboards;
using CodeControl.Core.Common;
using CodeControl.Infrastructure.Paths;

namespace CodeControl.Infrastructure.Export;

/// <summary>
/// Guarda as imagens dos dashboards em &lt;dados&gt;/config/dashboard-images com nome aleatório. O tipo é conferido
/// pelos primeiros bytes (não pela extensão) e o tamanho é limitado, para o banco de configurações não depender
/// de arquivos fora da pasta de dados.
/// </summary>
public sealed class DashboardImageStore(AppPaths paths) : IDashboardImageStore
{
    public const long MaxBytes = 5 * 1024 * 1024;

    private string Folder => Path.Combine(paths.Config, "dashboard-images");

    public async Task<Result<string>> ImportAsync(string sourcePath, CancellationToken ct = default)
    {
        try
        {
            var info = new FileInfo(sourcePath);
            if (!info.Exists)
            {
                return Error.Validation("ImageFile", "Arquivo de imagem não encontrado.");
            }

            if (info.Length > MaxBytes)
            {
                return Error.Validation("ImageFile", "A imagem pode ter até 5 MB.");
            }

            var bytes = await File.ReadAllBytesAsync(sourcePath, ct);
            var extension = Detect(bytes);
            if (extension is null)
            {
                return Error.Validation("ImageFile", "Use uma imagem PNG ou JPEG.");
            }

            Directory.CreateDirectory(Folder);
            var name = $"{Guid.NewGuid():N}.{extension}";
            await File.WriteAllBytesAsync(Path.Combine(Folder, name), bytes, ct);
            return name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Error.Validation("ImageFile", $"Não foi possível copiar a imagem: {ex.Message}");
        }
    }

    public string? Resolve(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(['/', '\\', ':']) >= 0 || fileName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var path = Path.Combine(Folder, fileName);
        return File.Exists(path) ? path : null;
    }

    private static string? Detect(byte[] b) =>
        b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? "png"
        : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? "jpg"
        : null;
}
