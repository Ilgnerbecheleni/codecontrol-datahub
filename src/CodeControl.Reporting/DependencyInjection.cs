using CodeControl.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeControl.Reporting;

public static class DependencyInjection
{
    /// <summary>
    /// Relatórios programados no motor. Requer <c>AddConfigStorage()</c>, o histórico (<c>AddHistorian()</c>) e os
    /// escritores de arquivo (<c>AddInfrastructure()</c>). O envio por e-mail usa a fila dos alarmes, se instalada.
    /// </summary>
    public static IServiceCollection AddReporting(this IServiceCollection services, ReportOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton(_ => new ReportDatabase(Path.Combine(options.Directory, "reports.db")));
        services.AddSingleton<ReportGenerator>();
        services.AddSingleton(sp => new ReportEngine(
            sp.GetRequiredService<Core.Abstractions.IReportRepository>(),
            sp.GetRequiredService<ReportGenerator>(),
            sp.GetRequiredService<ReportDatabase>(),
            sp.GetService<INotificationQueue>(),
            options,
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<ReportEngine>>()));
        services.AddSingleton<IReportRuntime>(sp => sp.GetRequiredService<ReportEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<ReportEngine>());
        return services;
    }
}
