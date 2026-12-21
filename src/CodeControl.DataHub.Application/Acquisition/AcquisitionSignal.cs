using System.Threading.Channels;
using CodeControl.DataHub.Application.Abstractions;

namespace CodeControl.DataHub.Application.Acquisition;

/// <summary>
/// Sinal "o cadastro mudou". Vários avisos seguidos viram uma única reconciliação
/// (canal de capacidade 1 que descarta o excedente).
/// </summary>
public sealed class AcquisitionSignal : IDeviceChangeNotifier
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void NotifyChanged() => _channel.Writer.TryWrite(true);

    /// <summary>Espera um aviso ou o tempo limite, o que vier primeiro.</summary>
    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(timeout, time);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await _channel.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // tempo limite: segue para a reconciliação periódica
        }
    }
}
