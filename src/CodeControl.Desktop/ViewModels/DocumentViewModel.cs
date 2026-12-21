using CommunityToolkit.Mvvm.ComponentModel;

namespace CodeControl.Desktop.ViewModels;

/// <summary>
/// Base de toda tela aberta em aba. A janela principal chama <see cref="Refresh"/> periodicamente
/// (2×/s) só na aba visível: a atualização visual é independente da frequência de aquisição.
/// </summary>
public abstract partial class DocumentViewModel : ObservableObject
{
    private bool _loaded;

    protected DocumentViewModel(string key, string title, string glyph)
    {
        Key = key;
        _title = title;
        Glyph = glyph;
    }

    /// <summary>Identificador estável da tela (usado para não abrir duplicada e para salvar o layout).</summary>
    public string Key { get; }

    [ObservableProperty]
    private string _title;

    public string Glyph { get; }

    public virtual bool CanClose => true;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>Chamado ao abrir a aba pela primeira vez.</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        await LoadAsync();
    }

    protected virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Atualização periódica com dados do motor (thread da interface, sem I/O).</summary>
    public virtual void Refresh()
    {
    }

    /// <summary>Chamado quando a aba é fechada, para soltar eventos.</summary>
    public virtual void Close()
    {
    }
}
