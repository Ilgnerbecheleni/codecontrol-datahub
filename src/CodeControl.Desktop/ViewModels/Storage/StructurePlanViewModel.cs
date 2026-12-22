using System.Collections.ObjectModel;
using System.Windows.Input;
using CodeControl.Application.Security;
using CodeControl.Contracts;
using CodeControl.Core.Users;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Storage;

public sealed record StructureItemRow(string Table, string Description, string ActionText, StructureAction Action, string Statements, string Notes)
{
    public bool HasStatements => Statements.Length > 0;

    public bool HasNotes => Notes.Length > 0;

    public bool IsConflict => Action == StructureAction.Conflict;
}

/// <summary>
/// Prévia das alterações de estrutura (seção 16: nenhuma tabela é criada ou alterada sem o operador ver os comandos antes).
/// O motor só aplica se a prévia aprovada ainda for a atual (impressão digital dos comandos).
/// </summary>
public sealed partial class StructurePlanViewModel(IStorageRuntime storage, IUserSession session) : ObservableObject, IEditorDialog
{
    private Guid? _databaseId;
    private StructurePlan? _plan;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE9D5";

    [ObservableProperty]
    private string _saveText = "Fechar";

    [ObservableProperty]
    private string _windowTitle = "Estrutura do banco";

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<StructureItemRow> Items { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _script = string.Empty;

    [ObservableProperty]
    private bool _hasChanges;

    [ObservableProperty]
    private bool _applied;

    public string? ResultMessage { get; private set; }

    public async Task InitializeAsync(Guid? databaseId, string name)
    {
        _databaseId = databaseId;
        WindowTitle = $"Estrutura — {name}";
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        Items.Clear();
        Errors.Clear();
        _plan = await storage.InspectStructureAsync(_databaseId);
        if (_plan.Error is { } error)
        {
            Errors.Add(error);
        }

        foreach (var item in _plan.Items)
        {
            Items.Add(new StructureItemRow(
                item.Table, item.Description,
                item.Action switch
                {
                    StructureAction.Ok => "Em dia",
                    StructureAction.Create => "Será criada",
                    StructureAction.AddColumns => "Receberá colunas",
                    _ => "Conflito (nada será alterado)",
                },
                item.Action, string.Join(";\n", item.Statements) + (item.Statements.Count > 0 ? ";" : string.Empty), string.Join("\n", item.Notes)));
        }

        HasChanges = _plan.HasChanges && _plan.Error is null;
        Script = string.Join(";\n\n", _plan.Statements) + (HasChanges ? ";" : string.Empty);
        var conflicts = _plan.Items.Count(i => i.Action == StructureAction.Conflict);
        Summary = _plan.Error is not null
            ? "Não foi possível ler a estrutura atual do banco."
            : HasChanges
                ? $"{_plan.Statements.Count()} comando(s) a executar em {_plan.Target}. Revise antes de aplicar: colunas existentes nunca são alteradas nem removidas."
                : $"A estrutura de {_plan.Target} está em dia. Nenhuma alteração necessária.";
        if (conflicts > 0)
        {
            Summary += $" {conflicts} conflito(s) de tipo exigem ajuste manual.";
        }

        SaveText = HasChanges ? "Aplicar alterações" : "Fechar";
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!HasChanges || _plan is null)
        {
            CloseRequested?.Invoke(this, Applied);
            return;
        }

        var auth = session.Require(Permission.ManageSettings);
        if (auth.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(auth));
            return;
        }

        var result = await storage.ApplyStructureAsync(_databaseId, _plan.Fingerprint, session.Current?.UserName ?? "desconhecido");
        if (!result.Success)
        {
            // A estrutura pode ter mudado desde a prévia: mostra a prévia nova e o motivo.
            await LoadAsync();
            Errors.Insert(0, result.Message);
            return;
        }

        Applied = true;
        ResultMessage = result.Message;
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, Applied);
}
