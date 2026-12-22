using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Storage;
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
        StoragePolicy sp => sp switch
        {
            StoragePolicy.Periodic => "Periódica (a cada intervalo)",
            StoragePolicy.OnChange => "Por alteração",
            StoragePolicy.Deadband => "Por deadband (variação absoluta)",
            StoragePolicy.Percent => "Por variação percentual",
            StoragePolicy.Event => "Por evento (condição)",
            StoragePolicy.Trigger => "Por gatilho (variável de disparo)",
            _ => "Híbrida (alteração + intervalo máximo)",
        },
        ConditionOperator op => op switch
        {
            ConditionOperator.GreaterThan => "maior que (>)",
            ConditionOperator.GreaterOrEqual => "maior ou igual (≥)",
            ConditionOperator.LessThan => "menor que (<)",
            ConditionOperator.LessOrEqual => "menor ou igual (≤)",
            ConditionOperator.Equal => "igual (=)",
            _ => "diferente (≠)",
        },
        TriggerEdge e => e switch
        {
            TriggerEdge.Rising => "Borda de subida (0 → 1)",
            TriggerEdge.Falling => "Borda de descida (1 → 0)",
            _ => "Qualquer mudança",
        },
        DataType d => d.ToString(),
        _ => value.ToString() ?? string.Empty,
    };
}
