using CodeControl.Contracts.Ipc;

namespace CodeControl.Desktop.Services;

public enum RuntimeMode
{
    /// <summary>Usa o serviço se ele responder; senão, o motor integrado (padrão).</summary>
    Auto,

    /// <summary>Sempre o serviço (a interface aguarda/reconecta se ele estiver parado).</summary>
    Service,

    /// <summary>Sempre o motor dentro da interface (útil para demonstração sem instalar o serviço).</summary>
    Embedded,
}

/// <summary>Lê <c>--runtime auto|service|embedded</c> e <c>--pipe-name</c> da linha de comando.</summary>
public sealed record RuntimeSelection(RuntimeMode Mode, string PipeName)
{
    public static RuntimeSelection Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var index = Array.IndexOf(args, "--runtime");
        var mode = RuntimeMode.Auto;
        if (index >= 0 && index + 1 < args.Length)
        {
            mode = args[index + 1].ToLowerInvariant() switch
            {
                "service" or "servico" or "serviço" => RuntimeMode.Service,
                "embedded" or "integrado" => RuntimeMode.Embedded,
                _ => RuntimeMode.Auto,
            };
        }

        return new RuntimeSelection(mode, RuntimeProtocol.ResolvePipeName(args));
    }
}
