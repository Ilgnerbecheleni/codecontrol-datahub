using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Windows.Input;
using CodeControl.Contracts;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Storage;

/// <summary>Visualizador de tabelas (somente leitura): as últimas linhas de uma tabela do histórico local ou de um banco externo.</summary>
public sealed partial class TableBrowserViewModel(IStorageRuntime storage) : ObservableObject, IEditorDialog
{
    public static readonly IReadOnlyList<int> RowLimits = [50, 100, 200];

    private Guid? _databaseId;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE8A9";

    public string SaveText => "Fechar";

    [ObservableProperty]
    private string _windowTitle = "Visualizar tabelas";

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<string> Tables { get; } = [];

    public IReadOnlyList<int> Limits => RowLimits;

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    [ObservableProperty]
    private string? _selectedTable;

    [ObservableProperty]
    private int _selectedLimit = 100;

    [ObservableProperty]
    private DataView? _rows;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    public async Task InitializeAsync(Guid? databaseId, string name)
    {
        _databaseId = databaseId;
        WindowTitle = $"Tabelas — {name}";
        try
        {
            foreach (var table in await storage.ListTablesAsync(databaseId))
            {
                Tables.Add(table);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Errors.Add($"Falha ao listar as tabelas: {ex.Message}");
            return;
        }

        if (Tables.Count == 0)
        {
            Status = "Nenhuma tabela encontrada. Use \"Verificar estrutura\" para criá-las.";
            return;
        }

        SelectedTable = Tables.FirstOrDefault(t => t is "HistoryView" or "History") ?? Tables[0];
    }

    partial void OnSelectedTableChanged(string? value) => _ = LoadSafeAsync();

    partial void OnSelectedLimitChanged(int value) => _ = LoadSafeAsync();

    [RelayCommand]
    private Task RefreshAsync() => LoadSafeAsync();

    private async Task LoadSafeAsync()
    {
        if (IsLoading)
        {
            _reloadPending = true; // a troca feita durante a leitura é atendida assim que ela terminar
            return;
        }

        IsLoading = true;
        try
        {
            do
            {
                _reloadPending = false;
                if (SelectedTable is { } table)
                {
                    await LoadTableAsync(table);
                }
            }
            while (_reloadPending);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private bool _reloadPending;

    private async Task LoadTableAsync(string table)
    {
        Errors.Clear();
        try
        {
            var preview = await storage.PreviewTableAsync(_databaseId, table, SelectedLimit);
            if (table != SelectedTable)
            {
                return; // outra tabela foi escolhida enquanto esta era lida
            }

            if (preview.Error is { } error)
            {
                Errors.Add(error);
                Rows = null;
                Status = string.Empty;
                return;
            }

            var data = new DataTable(preview.Table) { Locale = CultureInfo.CurrentCulture };
            foreach (var column in preview.Columns)
            {
                // Coluna com '.' ou '/' quebra o caminho de binding do DataGrid; o nome real fica no cabeçalho.
                data.Columns.Add(new DataColumn(column.Replace('.', '_').Replace('/', '_'), typeof(string)) { Caption = column });
            }

            foreach (var row in preview.Rows)
            {
                data.Rows.Add([.. row.Cast<object?>().Select(v => v ?? (object)DBNull.Value)]);
            }

            Rows = data.DefaultView;
            var total = preview.TotalRows is { } t ? $" de {t.ToString("N0", CultureInfo.CurrentCulture)}" : string.Empty;
            Status = $"{preview.Rows.Count.ToString("N0", CultureInfo.CurrentCulture)} linha(s){total} · mais recentes primeiro · somente leitura";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Errors.Add($"Falha ao ler a tabela: {ex.Message}");
        }
    }

    [RelayCommand]
    private void Save() => CloseRequested?.Invoke(this, true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
