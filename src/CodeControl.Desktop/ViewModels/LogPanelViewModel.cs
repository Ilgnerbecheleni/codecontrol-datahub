using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CodeControl.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

/// <summary>
/// Painel inferior de logs. Os eventos chegam de qualquer thread numa fila concorrente e são
/// aplicados à lista em lote pelo timer da interface (sem travar com rajadas de log).
/// </summary>
public sealed partial class LogPanelViewModel : ObservableObject
{
    private const int MaxEntries = 1000;
    private readonly ConcurrentQueue<LogEntry> _pending = new();
    private readonly ObservableCollection<LogEntry> _entries = [];

    public LogPanelViewModel(ILogFeed feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        foreach (var entry in feed.Snapshot().TakeLast(MaxEntries))
        {
            _entries.Add(entry);
        }

        feed.EntryAdded += (_, entry) => _pending.Enqueue(entry);
        Entries = CollectionViewSource.GetDefaultView(_entries);
        Entries.Filter = Matches;
        Entries.SortDescriptions.Add(new SortDescription(nameof(LogEntry.Sequence), ListSortDirection.Descending));
        Categories = ["Todas", "Serviço", "Runtime", "Application", "Storage", "Desktop"];
    }

    public ICollectionView Entries { get; }

    public IReadOnlyList<string> Categories { get; }

    [ObservableProperty]
    private bool _showDebug;

    [ObservableProperty]
    private bool _showInformation = true;

    [ObservableProperty]
    private bool _showWarning = true;

    [ObservableProperty]
    private bool _showError = true;

    [ObservableProperty]
    private string _selectedCategory = "Todas";

    [ObservableProperty]
    private string? _search;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarnings))]
    private int _warningCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    private int _errorCount;

    /// <summary>Usados pelo contador da barra de status, que fica em destaque quando há algo a ver.</summary>
    public bool HasWarnings => WarningCount > 0;

    public bool HasErrors => ErrorCount > 0;

    [ObservableProperty]
    private LogEntry? _selectedEntry;

    partial void OnShowDebugChanged(bool value) => Entries.Refresh();

    partial void OnShowInformationChanged(bool value) => Entries.Refresh();

    partial void OnShowWarningChanged(bool value) => Entries.Refresh();

    partial void OnShowErrorChanged(bool value) => Entries.Refresh();

    partial void OnSelectedCategoryChanged(string value) => Entries.Refresh();

    partial void OnSearchChanged(string? value) => Entries.Refresh();

    /// <summary>Aplica os logs pendentes (chamado pelo timer da interface).</summary>
    public void Flush()
    {
        while (_pending.TryDequeue(out var entry))
        {
            _entries.Add(entry);
            if (entry.Severity == LogSeverity.Warning)
            {
                WarningCount++;
            }
            else if (entry.Severity >= LogSeverity.Error)
            {
                ErrorCount++;
            }

        }

        while (_entries.Count > MaxEntries)
        {
            _entries.RemoveAt(0);
        }
    }

    [RelayCommand]
    private void Clear()
    {
        _entries.Clear();
        WarningCount = 0;
        ErrorCount = 0;
    }

    [RelayCommand]
    private void CopySelected()
    {
        if (SelectedEntry is { } e)
        {
            System.Windows.Clipboard.SetText($"{e.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{e.Severity}] {e.Category}: {e.Message}{Environment.NewLine}{e.Exception}");
        }
    }

    private bool Matches(object item)
    {
        if (item is not LogEntry e)
        {
            return false;
        }

        var severityOk = e.Severity switch
        {
            LogSeverity.Debug => ShowDebug,
            LogSeverity.Information => ShowInformation,
            LogSeverity.Warning => ShowWarning,
            _ => ShowError,
        };
        if (!severityOk)
        {
            return false;
        }

        // "Serviço" mostra tudo que veio do serviço; as demais categorias valem para as duas origens.
        if (SelectedCategory != "Todas" &&
            !e.Category.Equals(SelectedCategory, StringComparison.OrdinalIgnoreCase) &&
            !e.Category.StartsWith(SelectedCategory + " ·", StringComparison.OrdinalIgnoreCase) &&
            !e.Category.EndsWith("· " + SelectedCategory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(Search) || e.Message.Contains(Search, StringComparison.OrdinalIgnoreCase);
    }
}
