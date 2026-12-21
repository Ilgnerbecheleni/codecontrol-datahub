using CodeControl.Runtime.Engine;
using Microsoft.Extensions.Hosting;

namespace CodeControl.Runtime;

/// <summary>Liga o motor ao ciclo de vida do host: carrega o cadastro, inicia (se AutoStart) e para com segurança.</summary>
public sealed class RuntimeHostedService(AcquisitionEngine engine, RuntimeOptions options) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await engine.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (options.AutoStart)
        {
            await engine.StartAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => engine.StopAsync(CancellationToken.None);
}
