namespace CodeControl.Desktop.ViewModels;

/// <summary>Item do menu lateral.</summary>
/// <param name="Stage">Etapa do roadmap em que o módulo chega; nulo = disponível nesta versão.</param>
public sealed record NavigationItem(string Key, string Title, string Glyph, string Section, int? Stage = null, string? Description = null)
{
    public bool IsAvailable => Stage is null;

    public string Tooltip => Stage is null ? Title : $"{Title} — previsto para a etapa {Stage}";
}

public interface INavigator
{
    void Open(string key);
}

public static class NavigationCatalog
{
    /// <summary>Item que não abre aba: mostra o painel de logs no rodapé, sob demanda.</summary>
    public const string LogsKey = "logs";

    public static IReadOnlyList<NavigationItem> Items { get; } =
    [
        new("overview", "Visão geral", "\uE80F", "Operação"),
        new("devices", "Dispositivos", "\uE772", "Operação"),
        new("variables", "Variáveis", "\uE8FD", "Operação"),
        new("monitoring", "Monitoramento", "\uE7F4", "Operação"),
        new("communication", "Comunicação", "\uE839", "Conectividade"),
        new("mqtt", "Broker MQTT", "\uE753", "Conectividade"),
        new("mqtt-explorer", "MQTT Explorer", "\uE71D", "Conectividade"),
        new("database", "Banco de dados", "\uE8F1", "Dados"),
        new("history", "Históricos", "\uE81C", "Dados"),
        new("dashboards", "Dashboards", "\uE8A9", "Dados"),
        new("alarms", "Alarmes", "\uEA8F", "Eventos", null,
            "Alarmes por variável com histerese, atrasos, prioridades, reconhecimento e histórico de eventos."),
        new("notifications", "Notificações", "\uE91C", "Eventos", null,
            "Envio de alertas por e-mail (SMTP) com mensagens personalizadas e controle de repetição."),
        new("reports", "Relatórios", "\uE8A5", "Eventos", null,
            "Relatórios programados em PDF, Excel ou CSV, com envio por e-mail."),
        new("users", "Usuários", "\uE716", "Sistema", null,
            "Cadastro de usuários e grupos, permissões granulares, senhas, histórico de acessos e auditoria."),
        new("diagnostics", "Diagnósticos", "\uE9D9", "Sistema"),
        new(LogsKey, "Logs e eventos", "\uE7C3", "Sistema", null,
            "Painel com os logs do sistema, aberto só quando você precisa (também pelo contador na barra de status ou Ctrl+L)."),
        new("settings", "Configurações", "\uE713", "Sistema"),
        new("licensing", "Licenciamento", "\uE8D7", "Sistema", null,
            "Edição em uso, recursos disponíveis, código da máquina e ativação offline da licença."),
    ];

    public static NavigationItem? Find(string key) => Items.FirstOrDefault(i => i.Key == key);
}
