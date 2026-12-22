using System.Diagnostics;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Engine;

namespace CodeControl.Runtime.Drivers;

/// <summary>
/// "Testar conexão": abre uma conexão temporária com o driver do dispositivo, lê as variáveis
/// habilitadas uma vez e fecha. Não interfere no worker de aquisição em execução.
/// </summary>
public sealed class ConnectionTester(IProtocolDriverRegistry drivers)
{
    public async Task<ConnectionTestResult> TestAsync(Device device, IReadOnlyList<Variable> variables, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(variables);
        if (!drivers.Supports(device.Protocol))
        {
            return new ConnectionTestResult(false, $"Não há driver para {device.Protocol.DisplayName()} nesta versão.", null, 0, 0);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(device.TimeoutMs));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var driver = drivers.Create(device);
            await using (driver.ConfigureAwait(false))
            {
                await driver.ConnectAsync(timeout.Token).ConfigureAwait(false);
                if (driver.HandlesRequestTimeouts)
                {
                    // O driver limita cada requisição; o teste inteiro pode ter várias.
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                }

                var enabled = variables.Where(v => v.Enabled).ToList();
                IReadOnlyList<DriverReadResult> results = enabled.Count == 0 ? []
                    : driver.ReportsOnlyChanges ? await ListenAsync(driver, enabled, device, ct).ConfigureAwait(false)
                    : await driver.ReadAsync(enabled, timeout.Token).ConfigureAwait(false);
                await driver.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                stopwatch.Stop();

                var good = 0;
                foreach (var variable in enabled)
                {
                    var result = results.FirstOrDefault(r => r.VariableId == variable.Id);
                    if (result is not null && ValueConverter.Convert(variable, result).Quality == DataQuality.Good)
                    {
                        good++;
                    }
                }

                var bad = enabled.Count - good;
                var message = enabled.Count == 0
                    ? "Conexão estabelecida. Nenhuma variável habilitada para ler."
                    : driver.ReportsOnlyChanges
                        ? $"Conexão estabelecida. {good} de {enabled.Count} variável(is) receberam mensagem válida em {ListenWindow(device).TotalSeconds:0.#} s (mensagens retidas chegam na hora; as demais, quando o equipamento publicar)."
                        : $"Conexão estabelecida. {good} de {enabled.Count} variável(is) lida(s) com sucesso.";
                return new ConnectionTestResult(true, message, stopwatch.Elapsed.TotalMilliseconds, good, bad);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, $"Sem resposta de {DeviceEndpoint.Describe(device)} em {device.TimeoutMs} ms.", stopwatch.Elapsed.TotalMilliseconds, 0, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ConnectionTestResult(false, $"Falha: {ex.Message}", stopwatch.Elapsed.TotalMilliseconds, 0, 0);
        }
    }

    /// <summary>Protocolos orientados a eventos: escuta por uma janela curta, juntando o que chegar.</summary>
    private static async Task<IReadOnlyList<DriverReadResult>> ListenAsync(IProtocolDriver driver, List<Variable> variables, Device device, CancellationToken ct)
    {
        var collected = new Dictionary<Guid, DriverReadResult>();
        var deadline = DateTimeOffset.UtcNow + ListenWindow(device);
        while (DateTimeOffset.UtcNow < deadline && collected.Count < variables.Count)
        {
            foreach (var result in await driver.ReadAsync(variables, ct).ConfigureAwait(false))
            {
                if (result.Quality == DataQuality.Good || !collected.ContainsKey(result.VariableId))
                {
                    collected[result.VariableId] = result;
                }
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return [.. collected.Values];
    }

    private static TimeSpan ListenWindow(Device device) => TimeSpan.FromMilliseconds(Math.Clamp(device.TimeoutMs, 500, 5000));
}
