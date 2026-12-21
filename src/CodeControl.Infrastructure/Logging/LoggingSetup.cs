using Serilog;
using Serilog.Events;

namespace CodeControl.Infrastructure.Logging;

public static class LoggingSetup
{
    /// <summary>
    /// Logger padrão: arquivo com rotação diária e por tamanho (10 MB), 30 arquivos retidos,
    /// mais o sink em memória do painel. Mensagens nunca incluem senhas (os serviços não as registram).
    /// </summary>
    public static Serilog.Core.Logger Create(string logsDirectory, string fileName, InMemoryLogSink? memorySink, bool debug = false)
    {
        var config = new LoggerConfiguration()
            .MinimumLevel.Is(debug ? LogEventLevel.Debug : LogEventLevel.Information)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(logsDirectory, fileName + "-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 30,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");

        if (memorySink is not null)
        {
            config = config.WriteTo.Sink(memorySink);
        }

        return config.CreateLogger();
    }
}
