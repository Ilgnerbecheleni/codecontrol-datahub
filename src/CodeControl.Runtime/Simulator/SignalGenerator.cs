using CodeControl.Core.Simulation;

namespace CodeControl.Runtime.Simulator;

/// <summary>Formas de onda do simulador. Função pura do tempo (e do contador), testável sem relógio real.</summary>
public static class SignalGenerator
{
    public static double Generate(SimulatorSignalSettings settings, double elapsedSeconds, long sequence, Random random)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(random);
        var min = settings.Minimum;
        var max = settings.Maximum;
        var span = max - min;
        var period = settings.PeriodSeconds;
        var phase = elapsedSeconds % period / period; // 0..1

        return settings.Signal switch
        {
            SimulatorSignalType.Random => min + (random.NextDouble() * span),
            SimulatorSignalType.Sine => min + (span / 2) + (span / 2 * Math.Sin(2 * Math.PI * elapsedSeconds / period)),
            SimulatorSignalType.Ramp => min + (phase * span),
            SimulatorSignalType.Pulse => phase < 0.5 ? max : min,
            SimulatorSignalType.Counter => span <= 0 ? min : min + (sequence % (Math.Floor(span) + 1)),
            SimulatorSignalType.Constant => min,
            _ => min,
        };
    }
}
