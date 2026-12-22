using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodeControl.Core.Mqtt;

/// <summary>
/// Subconjunto de JSONPath usado para ler campos de payloads MQTT: <c>$</c> (raiz), <c>.campo</c>,
/// <c>['campo com espaço']</c> e índices <c>[0]</c>. Ex.: <c>$.energia.ativa</c>, <c>$.sensores[2].valor</c>.
/// Sem filtros nem expressões: o caminho aponta para um único valor, o que mantém a leitura previsível
/// e rápida (cada mensagem é interpretada uma vez e distribuída para todas as variáveis do tópico).
/// </summary>
public sealed class JsonPath
{
    private readonly Segment[] _segments;

    private JsonPath(string text, Segment[] segments)
    {
        Text = text;
        _segments = segments;
    }

    /// <summary>Caminho da raiz: o payload inteiro é o valor.</summary>
    public static JsonPath Root { get; } = new("$", []);

    public string Text { get; }

    public bool IsRoot => _segments.Length == 0;

    public static bool TryParse(string? text, out JsonPath path, out string error)
    {
        path = Root;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "$")
        {
            return true;
        }

        var s = text.Trim();
        var i = 0;
        if (s[0] == '$')
        {
            i = 1;
        }
        else if (s[0] != '.' && s[0] != '[')
        {
            s = "." + s; // aceita "temperatura" e "energia.ativa" sem o "$."
        }

        var segments = new List<Segment>();
        while (i < s.Length)
        {
            if (s[i] == '.')
            {
                var start = ++i;
                while (i < s.Length && s[i] != '.' && s[i] != '[')
                {
                    i++;
                }

                if (i == start)
                {
                    error = $"Caminho JSON inválido: nome de campo vazio na posição {start}.";
                    return false;
                }

                segments.Add(Segment.Property(s[start..i]));
            }
            else if (s[i] == '[')
            {
                i++;
                if (i < s.Length && (s[i] == '\'' || s[i] == '"'))
                {
                    var quote = s[i++];
                    var name = new StringBuilder();
                    while (i < s.Length && s[i] != quote)
                    {
                        if (s[i] == '\\' && i + 1 < s.Length)
                        {
                            i++;
                        }

                        name.Append(s[i++]);
                    }

                    if (i + 1 >= s.Length || s[i + 1] != ']')
                    {
                        error = "Caminho JSON inválido: colchete ou aspas sem fechamento.";
                        return false;
                    }

                    i += 2;
                    segments.Add(Segment.Property(name.ToString()));
                }
                else
                {
                    var start = i;
                    while (i < s.Length && s[i] != ']')
                    {
                        i++;
                    }

                    if (i >= s.Length || !int.TryParse(s.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    {
                        error = "Caminho JSON inválido: use [n] com um índice numérico ou ['campo'].";
                        return false;
                    }

                    i++;
                    segments.Add(Segment.Index(index));
                }
            }
            else
            {
                error = $"Caminho JSON inválido: caractere inesperado '{s[i]}' na posição {i}.";
                return false;
            }
        }

        path = new JsonPath(ToText(segments), [.. segments]);
        return true;
    }

    public static JsonPath Parse(string? text) =>
        TryParse(text, out var path, out var error) ? path : throw new FormatException(error);

    /// <summary>Procura o valor. Falso quando algum nível não existe (campo ausente).</summary>
    public bool TryEvaluate(JsonElement root, out JsonElement value)
    {
        value = root;
        foreach (var segment in _segments)
        {
            if (segment.Name is { } name)
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
                {
                    return false;
                }
            }
            else
            {
                if (value.ValueKind != JsonValueKind.Array || segment.ArrayIndex >= value.GetArrayLength())
                {
                    return false;
                }

                value = value[segment.ArrayIndex];
            }
        }

        return true;
    }

    /// <summary>
    /// Lista os campos "folha" (número, texto, booleano, nulo) de um documento, com o caminho de cada um.
    /// Usado para o usuário escolher visualmente os campos ao cadastrar variáveis a partir de uma mensagem.
    /// </summary>
    public static IReadOnlyList<JsonField> DiscoverFields(JsonElement root, int maxFields = 500, int maxDepth = 16)
    {
        var result = new List<JsonField>();
        Walk(root, [], 0);
        return result;

        void Walk(JsonElement element, List<Segment> path, int depth)
        {
            if (result.Count >= maxFields || depth > maxDepth)
            {
                return;
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        path.Add(Segment.Property(property.Name));
                        Walk(property.Value, path, depth + 1);
                        path.RemoveAt(path.Count - 1);
                    }

                    break;
                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        if (index >= 32)
                        {
                            break; // arrays grandes: só os primeiros itens viram sugestão
                        }

                        path.Add(Segment.Index(index++));
                        Walk(item, path, depth + 1);
                        path.RemoveAt(path.Count - 1);
                    }

                    break;
                default:
                    result.Add(new JsonField(ToText(path), element.ValueKind, element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText()));
                    break;
            }
        }
    }

    public override string ToString() => Text;

    private static string ToText(IEnumerable<Segment> segments)
    {
        var sb = new StringBuilder("$");
        foreach (var segment in segments)
        {
            if (segment.Name is { } name)
            {
                if (name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                {
                    sb.Append('.').Append(name);
                }
                else
                {
                    sb.Append("['").Append(name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)).Append("']");
                }
            }
            else
            {
                sb.Append('[').Append(segment.ArrayIndex.ToString(CultureInfo.InvariantCulture)).Append(']');
            }
        }

        return sb.ToString();
    }

    private readonly record struct Segment(string? Name, int ArrayIndex)
    {
        public static Segment Property(string name) => new(name, -1);

        public static Segment Index(int index) => new(null, index);
    }
}

/// <summary>Campo encontrado num JSON: caminho, tipo e valor de exemplo (texto).</summary>
public sealed record JsonField(string Path, JsonValueKind Kind, string Sample)
{
    /// <summary>Nome sugerido para a variável, derivado do caminho (ex.: "$.energia.ativa" → "energia_ativa").</summary>
    public string SuggestedName
    {
        get
        {
            var chars = Path.TrimStart('$').Select(c => c is '.' or '[' or ']' or '\'' ? '_' : c).ToArray();
            var name = new string(chars);
            while (name.Contains("__", StringComparison.Ordinal))
            {
                name = name.Replace("__", "_", StringComparison.Ordinal);
            }

            name = name.Trim('_');
            return name.Length == 0 ? "valor" : name;
        }
    }
}
