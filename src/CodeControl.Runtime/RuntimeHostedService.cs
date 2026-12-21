using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CodeControl.Runtime;

/// <summary>Liga o motor ao ciclo de vida do host: carrega o cadastro, inicia (se AutoStart) e para com segurança.</summary>
public sealed class RuntimeHostedService(AcquisitionEngine engine, RuntimeOptions options, IServiceProvider services) : IHostedService
{
    /// <summary>Chave em Settings com o último estado pedido pelo operador (Running, Paused ou Stopped).</summary>
    public const string DesiredStateKey = "runtime.desired-state";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await engine.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (!options.AutoStart)
        {
            return;
        }

        var desired = AcquisitionState.Running;
        if (options.RestoreLastState && services.GetService<ISettingsRepository>() is { } settings &&
            Enum.TryParse<AcquisitionState>(await settings.GetAsync(DesiredStateKey, cancellationToken).ConfigureAwait(false), out var saved))
        {
            desired = saved;
        }

        if (desired is AcquisitionState.Running or AcquisitionState.Paused)
        {
            await engine.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        if (desired == AcquisitionState.Paused)
        {
            await engine.PauseAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => engine.StopAsync(CancellationToken.None);
}
