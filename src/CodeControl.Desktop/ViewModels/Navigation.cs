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
    public static IReadOnlyList<NavigationItem> Items { get; } =
    [
        new("overview", "Visão geral", "\uE80F", "Operação"),
        new("devices", "Dispositivos", "\uE772", "Operação"),
        new("variables", "Variáveis", "\uE8FD", "Operação"),
        new("monitoring", "Monitoramento", "\uE7F4", "Operação"),
        new("communication", "Comunicação", "\uE839", "Conectividade", 3,
            "Drivers Modbus TCP e Modbus RTU, agrupamento de leituras, portas seriais compartilhadas e diagnóstico de tráfego."),
        new("mqtt", "Broker MQTT", "\uE753", "Conectividade", 4,
            "Broker MQTT integrado com autenticação obrigatória, clientes externos, MQTT Explorer e leitura de payload JSON."),
        new("database", "Banco de dados", "\uE8F1", "Dados", 5,
            "Histórico em SQLite, SQL Server, MySQL/MariaDB e PostgreSQL, retenção configurável e buffer offline (store and forward)."),
        new("history", "Históricos", "\uE81C", "Dados", 6,
            "Consulta histórica com gráficos, zoom, estatísticas e exportação CSV, XLSX, PNG e PDF."),
        new("dashboards", "Dashboards", "\uE8A9", "Dados", 6,
            "Editor visual de dashboards com indicadores, gauges, tanques, gráficos e modo tela cheia."),
        new("alarms", "Alarmes", "\uEA8F", "Eventos", 7,
            "Alarmes por variável com histerese, atrasos, prioridades, reconhecimento e histórico de eventos."),
        new("notifications", "Notificações", "\uE91C", "Eventos", 7,
            "Envio de alertas por e-mail (SMTP) com mensagens personalizadas e controle de repetição."),
        new("reports", "Relatórios", "\uE8A5", "Eventos", 8,
            "Relatórios e exportações programadas."),
        new("users", "Usuários", "\uE716", "Sistema", 8,
            "Cadastro de usuários e grupos, permissões granulares, bloqueio por inatividade e auditoria completa. Nesta versão, o administrador é criado na primeira execução e o histórico de acessos aparece em Configurações."),
        new("diagnostics", "Diagnósticos", "\uE9D9", "Sistema"),
        new("settings", "Configurações", "\uE713", "Sistema"),
        new("licensing", "Licenciamento", "\uE8D7", "Sistema", 9,
            "Licença por máquina, ativação offline assinada e edições FREE, STARTER, PROFESSIONAL e ENTERPRISE. Durante o desenvolvimento, todos os recursos ficam liberados."),
    ];

    public static NavigationItem? Find(string key) => Items.FirstOrDefault(i => i.Key == key);
}
