using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Users;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;

namespace CodeControl.Desktop.Converters;

/// <summary>Textos em português para enums do domínio. Um único lugar para a terminologia da interface.</summary>
public static class DisplayText
{
    public static string For(object? value) => value switch
    {
        null => string.Empty,
        DataQuality q => q switch
        {
            DataQuality.Good => "GOOD",
            DataQuality.Bad => "BAD",
            DataQuality.Uncertain => "UNCERTAIN",
            DataQuality.Stale => "STALE",
            DataQuality.Disconnected => "DISCONNECTED",
            DataQuality.Disabled => "DISABLED",
            _ => "WAITING",
        },
        DeviceConnectionState s => s switch
        {
            DeviceConnectionState.Connected => "Conectado",
            DeviceConnectionState.Connecting => "Conectando",
            DeviceConnectionState.Reconnecting => "Reconectando",
            DeviceConnectionState.Faulted => "Falha",
            DeviceConnectionState.Disabled => "Desabilitado",
            DeviceConnectionState.WaitingData => "Aguardando dados",
            _ => "Desconectado",
        },
        AcquisitionState a => a switch
        {
            AcquisitionState.Running => "Em execução",
            AcquisitionState.Paused => "Pausada",
            AcquisitionState.Starting => "Iniciando",
            AcquisitionState.Stopping => "Parando",
            _ => "Parada",
        },
        ProtocolType p => p.DisplayName(),
        UserRole r => r.DisplayName(),
        ScalingMode m => m switch
        {
            ScalingMode.FactorOffset => "Fator e offset",
            ScalingMode.Linear => "Escala linear",
            _ => "Nenhuma",
        },
        SimulatorSignalType t => t switch
        {
            SimulatorSignalType.Random => "Aleatório",
            SimulatorSignalType.Sine => "Senoide",
            SimulatorSignalType.Ramp => "Rampa",
            SimulatorSignalType.Pulse => "Pulso digital",
            SimulatorSignalType.Counter => "Contador",
            SimulatorSignalType.Constant => "Constante",
            _ => t.ToString(),
        },
        LogSeverity l => l switch
        {
            LogSeverity.Debug => "Debug",
            LogSeverity.Information => "Info",
            LogSeverity.Warning => "Aviso",
            LogSeverity.Error => "Erro",
            _ => "Crítico",
        },
        DataType d => d.ToString(),
        _ => value.ToString() ?? string.Empty,
    };
}
