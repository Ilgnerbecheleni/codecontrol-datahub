namespace CodeControl.Core.Mqtt;

/// <summary>
/// Regras de tópicos MQTT (especificação MQTT 3.1.1/5.0, seção 4.7): níveis separados por '/',
/// curinga de um nível '+' e de vários níveis '#' (só no fim). Implementado aqui, sem depender da
/// biblioteca MQTT, porque validação de cadastro é regra de domínio (Core não conhece MQTTnet).
/// </summary>
public static class MqttTopic
{
    public const int MaxLength = 65535;

    /// <summary>Tópico de publicação: não pode ter curingas nem ser vazio.</summary>
    public static string? ValidateTopicName(string? topic)
    {
        if (string.IsNullOrEmpty(topic))
        {
            return "Informe o tópico.";
        }

        if (topic.Length > MaxLength)
        {
            return $"O tópico deve ter no máximo {MaxLength} caracteres.";
        }

        if (topic.Contains('\0', StringComparison.Ordinal))
        {
            return "O tópico não pode conter o caractere nulo.";
        }

        return topic.AsSpan().IndexOfAny('+', '#') >= 0
            ? "Tópicos de publicação não podem conter os curingas + ou #."
            : null;
    }

    /// <summary>Filtro de assinatura: '+' ocupa um nível inteiro; '#' só como último nível.</summary>
    public static string? ValidateFilter(string? filter)
    {
        if (string.IsNullOrEmpty(filter))
        {
            return "Informe o tópico.";
        }

        if (filter.Length > MaxLength)
        {
            return $"O tópico deve ter no máximo {MaxLength} caracteres.";
        }

        if (filter.Contains('\0', StringComparison.Ordinal))
        {
            return "O tópico não pode conter o caractere nulo.";
        }

        var levels = filter.Split('/');
        for (var i = 0; i < levels.Length; i++)
        {
            var level = levels[i];
            if (level.Contains('#', StringComparison.Ordinal) && (level != "#" || i != levels.Length - 1))
            {
                return "O curinga # deve ocupar sozinho o último nível do tópico (ex.: fabrica/#).";
            }

            if (level.Contains('+', StringComparison.Ordinal) && level != "+")
            {
                return "O curinga + deve ocupar um nível inteiro do tópico (ex.: fabrica/+/temperatura).";
            }
        }

        return null;
    }

    public static bool HasWildcards(string filter) => filter.AsSpan().IndexOfAny('+', '#') >= 0;

    /// <summary>
    /// Verdadeiro se o tópico (sem curingas) casa com o filtro. Tópicos iniciados por '$' (ex.: $SYS)
    /// não casam com filtros iniciados por curinga, como manda a especificação.
    /// </summary>
    public static bool Matches(string filter, string topic)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(topic);
        if (topic.StartsWith('$') && (filter.StartsWith('+') || filter.StartsWith('#')))
        {
            return false;
        }

        var f = filter.AsSpan();
        var t = topic.AsSpan();
        while (true)
        {
            var fEnd = f.IndexOf('/');
            var fLevel = fEnd < 0 ? f : f[..fEnd];
            if (fLevel is "#")
            {
                return true;
            }

            var tEnd = t.IndexOf('/');
            var tLevel = tEnd < 0 ? t : t[..tEnd];
            if (fLevel is not "+" && !fLevel.SequenceEqual(tLevel))
            {
                return false;
            }

            if (fEnd < 0 || tEnd < 0)
            {
                // "a/#" também casa com "a" (o # inclui o nível pai).
                return (fEnd < 0 && tEnd < 0) || (tEnd < 0 && f[(fEnd + 1)..] is "#");
            }

            f = f[(fEnd + 1)..];
            t = t[(tEnd + 1)..];
        }
    }

    /// <summary>
    /// Verdadeiro se tudo que <paramref name="filter"/> pode receber também é coberto por <paramref name="allowed"/>.
    /// Usado nas permissões do broker: quem só pode assinar "linha1/#" não pode assinar "#".
    /// </summary>
    public static bool IsCoveredBy(string filter, string allowed)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(allowed);
        var f = filter.Split('/');
        var a = allowed.Split('/');
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] == "#")
            {
                return true;
            }

            if (i >= f.Length)
            {
                return false;
            }

            if (f[i] == "#")
            {
                return false; // o filtro pede mais níveis do que a regra libera
            }

            if (a[i] == "+")
            {
                continue;
            }

            if (f[i] == "+" || f[i] != a[i])
            {
                return false;
            }
        }

        return f.Length == a.Length;
    }

    /// <summary>Troca caracteres proibidos num nível de tópico (curingas e '/') por '_'.</summary>
    public static string SanitizeLevel(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var chars = value.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is '/' or '+' or '#' or '\0')
            {
                chars[i] = '_';
            }
        }

        return chars.Length == 0 ? "_" : new string(chars);
    }
}
