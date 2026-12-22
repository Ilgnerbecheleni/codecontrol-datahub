namespace CodeControl.Runtime.Engine;

/// <summary>
/// Recebe cada amostra processada pelo motor (histórico, bancos externos, alarmes futuros).
/// <para>
/// Contrato: <see cref="OnSample"/> roda no processador único do motor e <b>não pode bloquear nem lançar</b>.
/// A implementação só enfileira (ex.: <c>Channel.TryWrite</c>) e faz o trabalho pesado na própria tarefa.
/// Assim, um banco lento nunca atrasa a aquisição (seção 16: falha de destino não interrompe a aquisição).
/// </para>
/// </summary>
public interface IAcquisitionSampleSink
{
    void OnSample(in AcquiredSample sample);
}
