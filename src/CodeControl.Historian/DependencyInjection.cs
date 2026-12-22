using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Storage;
using CodeControl.Historian.External;
using CodeControl.Historian.Local;
using CodeControl.Historian.Recording;
using CodeControl.Runtime.Buffering;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Historian;

public static class DependencyInjection
{
    /// <summary>Armazenamento completo no motor (histórico, buffer, bancos externos). Requer <c>AddRuntime()</c> e <c>AddConfigStorage()</c>.</summary>
    public static IServiceCollection AddHistorian(this IServiceCollection services, HistorianOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton(sp => new HistoryDatabase(Path.Combine(ResolveDirectory(sp, options.HistoryDirectory, "history"), "history.db")));
        services.AddSingleton(sp =>
        {
            // Inicializado já na criação: a republicação MQTT pode usar o buffer antes de o módulo de armazenamento iniciar.
            var buffer = new BufferDatabase(Path.Combine(ResolveDirectory(sp, options.BufferDirectory, "buffer"), "buffer.db"));
            buffer.Initialize();
            return buffer;
        });
        services.AddSingleton<IOfflineBuffer>(sp => sp.GetRequiredService<BufferDatabase>());
        services.AddSingleton<HistoryMaintenance>();
        services.AddSingleton<HistoryRecorder>();
        services.AddSingleton<IAcquisitionSampleSink>(sp => sp.GetRequiredService<HistoryRecorder>());
        services.AddSingleton<RetentionService>();
        services.AddSingleton<DatabaseConnectionFactory>();
        services.AddSingleton<StorageRuntimeService>();
        services.AddSingleton<IStorageRuntime>(sp => sp.GetRequiredService<StorageRuntimeService>());
        services.AddHostedService(sp => sp.GetRequiredService<StorageRuntimeService>());
        return services;
    }

    /// <summary>
    /// Pasta configurada em <see cref="StorageLimits.Directory"/> (lida uma vez, ao iniciar o motor) ou a padrão.
    /// Trocar a pasta não move nem apaga os arquivos antigos.
    /// </summary>
    private static string ResolveDirectory(IServiceProvider sp, string fallback, string subfolder)
    {
        var settings = sp.GetRequiredService<ISettingsRepository>();
        try
        {
            var limits = StorageLimits.Read(settings.GetAsync(StorageLimits.SettingsKey).GetAwaiter().GetResult());
            return string.IsNullOrWhiteSpace(limits.Directory) ? fallback : Path.Combine(limits.Directory, subfolder);
        }
        catch (System.Text.Json.JsonException)
        {
            return fallback;
        }
    }
}
