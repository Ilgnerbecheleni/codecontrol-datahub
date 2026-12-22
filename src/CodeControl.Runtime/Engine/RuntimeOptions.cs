using CodeControl.Contracts;

namespace CodeControl.Runtime.Engine;

public sealed class RuntimeOptions
{
    /// <summary>Arquivo onde contadores e horímetros das variáveis calculadas guardam o estado. Nulo = só memória.</summary>
    public string? CalculationStateFile { get; set; }

    /// <summary>Capacidade da fila de amostras entre os drivers e o processador. Fila sempre limitada.</summary>
    public int SampleQueueCapacity { get; set; } = 50_000;

    /// <summary>Teto da espera entre reconexões.</summary>
    public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Inicia a aquisição automaticamente quando o host sobe (usado pelo Windows Service).</summary>
    public bool AutoStart { get; set; }

    /// <summary>Texto mostrado na barra de status sobre onde o motor executa.</summary>
    public string HostDescription { get; set; } = "Integrado à interface";

    public RuntimeHostKind HostKind { get; set; } = RuntimeHostKind.Embedded;

    /// <summary>
    /// Com <see cref="AutoStart"/>, retoma o último estado pedido pelo operador (salvo no banco) em vez de
    /// sempre iniciar. Na primeira execução, sem estado salvo, inicia.
    /// </summary>
    public bool RestoreLastState { get; set; }
}
