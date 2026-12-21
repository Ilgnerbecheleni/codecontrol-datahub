namespace CodeControl.Desktop.ViewModels;

/// <summary>Módulo ainda não implementado: mostra o que vem e em qual etapa, sem simular funcionamento.</summary>
public sealed class PlaceholderViewModel(NavigationItem item) : DocumentViewModel(item.Key, item.Title, item.Glyph)
{
    public string StageText => $"Previsto para a etapa {item.Stage} do roadmap";

    public string Description => item.Description ?? string.Empty;
}
