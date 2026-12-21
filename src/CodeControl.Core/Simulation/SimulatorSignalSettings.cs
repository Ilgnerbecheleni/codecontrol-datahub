using CodeControl.Core.Common;

namespace CodeControl.Core.Simulation;

public enum SimulatorSignalType
{
    Random,
    Sine,
    Ramp,
    Pulse,
    Counter,
    Constant,
}

/// <summary>
/// Sinal gerado pelo simulador interno para uma variável. Os valores gerados são <b>brutos</b>:
/// a conversão de engenharia da variável é aplicada depois, igual a um equipamento real.
/// </summary>
/// <param name="FailureRatePercent">Probabilidade (0 a 100) de cada leitura falhar com qualidade BAD.</param>
public sealed record SimulatorSignalSettings(
    SimulatorSignalType Signal = SimulatorSignalType.Sine,
    double Minimum = 0,
    double Maximum = 100,
    double PeriodSeconds = 30,
    double FailureRatePercent = 0)
{
    public static IEnumerable<Error> Validate(SimulatorSignalSettings? settings)
    {
        if (settings is null)
        {
            yield break;
        }

        if (!Enum.IsDefined(settings.Signal))
        {
            yield return Error.Validation("Simulation.Signal", "Tipo de sinal inválido.");
        }

        if (!double.IsFinite(settings.Minimum) || !double.IsFinite(settings.Maximum) || settings.Minimum > settings.Maximum)
        {
            yield return Error.Validation("Simulation.Minimum", "No simulador, o mínimo deve ser menor ou igual ao máximo.");
        }

        if (settings.PeriodSeconds is <= 0 or > 86_400 || !double.IsFinite(settings.PeriodSeconds))
        {
            yield return Error.Validation("Simulation.PeriodSeconds", "O período do sinal deve estar entre 0 e 86400 segundos.");
        }

        if (settings.FailureRatePercent is < 0 or > 100 || !double.IsFinite(settings.FailureRatePercent))
        {
            yield return Error.Validation("Simulation.FailureRatePercent", "A taxa de falhas deve estar entre 0 e 100 %.");
        }
    }
}

/// <summary>Configuração do dispositivo simulador (guardada em <c>Device.ConnectionSettingsJson</c>).</summary>
/// <param name="CommunicationFailureRatePercent">Probabilidade (0 a 100) de cada ciclo de leitura perder a comunicação, para testar reconexão.</param>
/// <param name="ResponseDelayMs">Atraso artificial de resposta, para simular equipamentos lentos.</param>
public sealed record SimulatorDeviceSettings(double CommunicationFailureRatePercent = 0, int ResponseDelayMs = 0)
{
    public static IEnumerable<Error> Validate(SimulatorDeviceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.CommunicationFailureRatePercent is < 0 or > 100 || !double.IsFinite(settings.CommunicationFailureRatePercent))
        {
            yield return Error.Validation("Simulator.CommunicationFailureRatePercent", "A taxa de falhas de comunicação deve estar entre 0 e 100 %.");
        }

        if (settings.ResponseDelayMs is < 0 or > 10_000)
        {
            yield return Error.Validation("Simulator.ResponseDelayMs", "O atraso de resposta deve estar entre 0 e 10000 ms.");
        }
    }
}
