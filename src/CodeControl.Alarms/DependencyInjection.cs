using CodeControl.Contracts;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeControl.Alarms;

public static class DependencyInjection
{
    /// <summary>Motor de alarmes e notificações no motor de aquisição. Requer <c>AddRuntime()</c> e <c>AddConfigStorage()</c>.</summary>
    public static IServiceCollection AddAlarms(this IServiceCollection services, AlarmOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton(_ => new EventDatabase(Path.Combine(options.Directory, "events.db")));
        services.AddSingleton<SmtpSettingsProvider>();
        services.AddSingleton<INotificationChannel, EmailChannel>();
        services.AddSingleton<NotificationDispatcher>();
        services.AddSingleton<IAlarmInputs>(sp => new AcquisitionAlarmInputs(sp.GetRequiredService<AcquisitionEngine>));
        services.AddSingleton(sp => new AlarmEngine(
            sp.GetRequiredService<EventDatabase>(),
            sp.GetRequiredService<Core.Abstractions.IAlarmRepository>(),
            sp.GetRequiredService<Core.Abstractions.INotificationGroupRepository>(),
            sp.GetRequiredService<Core.Abstractions.IVariableRepository>(),
            sp.GetRequiredService<Core.Abstractions.IDeviceRepository>(),
            sp.GetRequiredService<IAlarmInputs>(),
            sp.GetRequiredService<NotificationDispatcher>(),
            async ct =>
            {
                // Banco e MQTT são opcionais no host: sem o módulo, os alarmes daquele tipo ficam sem leitura (estado mantido).
                var storage = sp.GetService<IStorageRuntime>() is { } s ? await s.GetStatusAsync(ct).ConfigureAwait(false) : null;
                var mqtt = sp.GetService<IMqttRuntime>() is { } m ? await m.GetConnectionStatusesAsync(ct).ConfigureAwait(false) : null;
                return new SystemReadings(storage, mqtt);
            },
            options,
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<IAcquisitionSampleSink>(sp => sp.GetRequiredService<AlarmEngine>());
        services.AddSingleton<IAlarmRuntime>(sp => sp.GetRequiredService<AlarmEngine>());
        services.AddSingleton<INotificationQueue>(sp => new EmailNotificationQueue(
            sp.GetRequiredService<EventDatabase>(), sp.GetRequiredService<Core.Abstractions.INotificationGroupRepository>(), sp.GetRequiredService<NotificationDispatcher>(), sp.GetService<TimeProvider>()));
        services.AddHostedService(sp => sp.GetRequiredService<AlarmEngine>());
        return services;
    }
}
