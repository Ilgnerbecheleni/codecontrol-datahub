using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;

namespace CodeControl.Desktop.ViewModels.Mqtt;

/// <summary>Fonte de dados MQTT: broker interno (Id nulo) ou uma conexão externa cadastrada.</summary>
public sealed record MqttSourceOption(Guid? Id, string Name)
{
    public bool IsInternal => Id is null;

    public override string ToString() => Name;
}

/// <summary>
/// Diálogo de edição genérico (mesma moldura para todos os editores MQTT): título, erros, salvar/cancelar.
/// Em TS seria uma interface de "props" do componente de diálogo; aqui a janela só conhece este contrato.
/// </summary>
public interface IEditorDialog
{
    string WindowTitle { get; }

    string Glyph { get; }

    string SaveText { get; }

    ObservableCollection<string> Errors { get; }

    ICommand SaveCommand { get; }

    ICommand CancelCommand { get; }

    event EventHandler<bool>? CloseRequested;
}

/// <summary>
/// Consulta periódica assíncrona ao motor a partir do tick da interface (síncrono, 2×/s):
/// respeita um intervalo mínimo e nunca dispara uma consulta enquanto a anterior não terminou.
/// </summary>
internal sealed class Poller(TimeSpan interval)
{
    private DateTime _last = DateTime.MinValue;
    private bool _running;

    public void Reset() => _last = DateTime.MinValue;

    public void Tick(Func<Task> work, Action<Exception> onError)
    {
        if (_running || DateTime.UtcNow - _last < interval)
        {
            return;
        }

        _running = true;
        _last = DateTime.UtcNow;
        _ = RunAsync(work, onError);
    }

    private async Task RunAsync(Func<Task> work, Action<Exception> onError)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            onError(ex);
        }
        finally
        {
            _running = false;
        }
    }
}

internal static class MqttFormat
{
    private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;

    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024d).ToString("0.0", Culture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / 1024d / 1024d).ToString("0.0", Culture) + " MB",
        _ => (bytes / 1024d / 1024d / 1024d).ToString("0.00", Culture) + " GB",
    };

    public static string Rate(double perSecond) => perSecond.ToString(perSecond < 10 ? "0.0" : "0", Culture) + "/s";

    public static string Count(long value) => value.ToString("N0", Culture);

    public static string Time(DateTimeOffset? value) => value is { } v ? v.ToLocalTime().ToString("dd/MM HH:mm:ss", Culture) : "—";

    public static string Duration(TimeSpan span) => span.TotalDays >= 1
        ? $"{(int)span.TotalDays}d {span.Hours}h"
        : span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes:00}min" : span.TotalMinutes >= 1 ? $"{span.Minutes}min {span.Seconds:00}s" : $"{Math.Max(0, span.Seconds)}s";

    public static string Ago(DateTimeOffset? value)
    {
        if (value is not { } v)
        {
            return "—";
        }

        var span = DateTimeOffset.UtcNow - v;
        return span.TotalSeconds < 2 ? "agora" : "há " + Duration(span);
    }

    /// <summary>
    /// Sincroniza uma coleção exibida com dados novos sem recriá-la: mantém a rolagem da tabela e só
    /// substitui as linhas que mudaram (os registros comparam por valor).
    /// </summary>
    public static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], source[i]))
                {
                    target[i] = source[i];
                }
            }
            else
            {
                target.Add(source[i]);
            }
        }

        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }
}
