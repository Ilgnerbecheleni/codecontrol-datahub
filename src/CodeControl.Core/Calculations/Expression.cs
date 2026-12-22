using System.Globalization;
using System.Text;
using CodeControl.Core.Values;

namespace CodeControl.Core.Calculations;

/// <summary>Erro de sintaxe ou de referência numa expressão, com a posição (base 0) para mostrar ao usuário.</summary>
public sealed class ExpressionException(string message, int position) : Exception(message)
{
    public int Position { get; } = position;
}

/// <summary>Nó da árvore sintática. Só existem estes tipos: não há como chamar código arbitrário.</summary>
public abstract record ExprNode(int Position);

public sealed record NumberNode(double Value, int Position) : ExprNode(Position);

public sealed record ReferenceNode(string Name, int Position) : ExprNode(Position);

public sealed record UnaryNode(string Operator, ExprNode Operand, int Position) : ExprNode(Position);

public sealed record BinaryNode(string Operator, ExprNode Left, ExprNode Right, int Position) : ExprNode(Position);

public sealed record CallNode(string Function, IReadOnlyList<ExprNode> Arguments, int Position) : ExprNode(Position);

/// <summary>
/// Interpretador restrito de expressões (seção 27): números, referências a variáveis entre colchetes,
/// operadores matemáticos, comparações, lógicos, condicional e uma lista fechada de funções.
/// Nada de reflexão, compilação ou execução de código: a expressão vira uma árvore e é avaliada nó a nó.
/// </summary>
/// <example>
/// <code>
/// [Tensão L1] * [Corrente L1] / 1000
/// media([Temp 1], [Temp 2], [Temp 3])
/// se([Nível] &lt; 20 e [Bomba ligada], 1, 0)
/// horimetro([Bomba ligada])
/// </code>
/// </example>
public sealed class CalculatedExpression
{
    public const int MaxLength = 1024;
    public const int MaxDepth = 48;

    /// <summary>Funções aceitas: nome (pt-BR e inglês) → (mínimo, máximo de argumentos). -1 = sem limite.</summary>
    public static readonly IReadOnlyDictionary<string, (int Min, int Max, string Help)> Functions = new Dictionary<string, (int, int, string)>(StringComparer.OrdinalIgnoreCase)
    {
        ["se"] = (3, 3, "se(condição; valor se verdadeiro; valor se falso)"),
        ["if"] = (3, 3, "if(condição, a, b)"),
        ["min"] = (1, -1, "min(a; b; …) menor valor"),
        ["max"] = (1, -1, "max(a; b; …) maior valor"),
        ["media"] = (1, -1, "media(a; b; …) média"),
        ["avg"] = (1, -1, "avg(a, b, …)"),
        ["soma"] = (1, -1, "soma(a; b; …)"),
        ["sum"] = (1, -1, "sum(a, b, …)"),
        ["abs"] = (1, 1, "abs(x) valor absoluto"),
        ["arred"] = (1, 2, "arred(x; casas)"),
        ["round"] = (1, 2, "round(x, digits)"),
        ["raiz"] = (1, 1, "raiz(x) raiz quadrada"),
        ["sqrt"] = (1, 1, "sqrt(x)"),
        ["pot"] = (2, 2, "pot(base; expoente)"),
        ["pow"] = (2, 2, "pow(x, y)"),
        ["piso"] = (1, 1, "piso(x) arredonda para baixo"),
        ["floor"] = (1, 1, "floor(x)"),
        ["teto"] = (1, 1, "teto(x) arredonda para cima"),
        ["ceil"] = (1, 1, "ceil(x)"),
        ["limitar"] = (3, 3, "limitar(x; mínimo; máximo)"),
        ["clamp"] = (3, 3, "clamp(x, lo, hi)"),
        ["contador"] = (1, 1, "contador(condição) conta as vezes que a condição passa de falsa a verdadeira"),
        ["counter"] = (1, 1, "counter(condition)"),
        ["horimetro"] = (1, 1, "horimetro(condição) horas acumuladas com a condição verdadeira"),
        ["hourmeter"] = (1, 1, "hourmeter(condition)"),
    };

    private CalculatedExpression(string text, ExprNode root, IReadOnlyList<string> references)
    {
        Text = text;
        Root = root;
        References = references;
    }

    public string Text { get; }

    public ExprNode Root { get; }

    /// <summary>Nomes referenciados, sem repetição, na ordem em que aparecem.</summary>
    public IReadOnlyList<string> References { get; }

    /// <summary>Verdadeiro se a expressão usa contador ou horímetro (guarda estado entre avaliações).</summary>
    public bool IsStateful => HasStatefulCall(Root);

    public static CalculatedExpression Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ExpressionException("Informe a expressão.", 0);
        }

        if (text.Length > MaxLength)
        {
            throw new ExpressionException($"A expressão pode ter no máximo {MaxLength} caracteres.", MaxLength);
        }

        var parser = new Parser(Tokenize(text));
        var root = parser.ParseAll();
        var refs = new List<string>();
        Collect(root, refs);
        return new CalculatedExpression(text.Trim(), root, refs);
    }

    public static bool TryParse(string? text, out CalculatedExpression? expression, out string? error)
    {
        try
        {
            expression = Parse(text);
            error = null;
            return true;
        }
        catch (ExpressionException ex)
        {
            expression = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Avalia a expressão. Leituras ausentes ou ruins não viram número inventado (seção 17).</summary>
    public CalculationResult Evaluate(ICalculationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var state = new EvalState(context);
        try
        {
            var value = state.Eval(Root, 0);
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return CalculationResult.Fail("O resultado não é um número válido (divisão por zero ou fora do intervalo).", DataQuality.Bad);
            }

            return new CalculationResult(value, state.Quality, state.Quality == DataQuality.Good ? null : state.Note);
        }
        catch (CalculationFailure failure)
        {
            return CalculationResult.Fail(failure.Message, failure.Quality);
        }
    }

    private static bool HasStatefulCall(ExprNode node) => node switch
    {
        CallNode call => IsStatefulFunction(call.Function) || call.Arguments.Any(HasStatefulCall),
        UnaryNode u => HasStatefulCall(u.Operand),
        BinaryNode b => HasStatefulCall(b.Left) || HasStatefulCall(b.Right),
        _ => false,
    };

    private static bool IsStatefulFunction(string name) =>
        name.Equals("contador", StringComparison.OrdinalIgnoreCase) || name.Equals("counter", StringComparison.OrdinalIgnoreCase)
        || name.Equals("horimetro", StringComparison.OrdinalIgnoreCase) || name.Equals("hourmeter", StringComparison.OrdinalIgnoreCase);

    private static void Collect(ExprNode node, List<string> refs)
    {
        switch (node)
        {
            case ReferenceNode r when !refs.Contains(r.Name, StringComparer.OrdinalIgnoreCase):
                refs.Add(r.Name);
                break;
            case UnaryNode u:
                Collect(u.Operand, refs);
                break;
            case BinaryNode b:
                Collect(b.Left, refs);
                Collect(b.Right, refs);
                break;
            case CallNode c:
                foreach (var a in c.Arguments)
                {
                    Collect(a, refs);
                }

                break;
        }
    }

    // ---------------------------------------------------------------- léxico

    private enum TokenKind
    {
        Number,
        Reference,
        Identifier,
        Operator,
        LeftParen,
        RightParen,
        Separator,
        End,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position, double Number = 0);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                var start = i;
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.'))
                {
                    i++;
                }

                if (i < text.Length && (text[i] is 'e' or 'E') && i + 1 < text.Length && (char.IsAsciiDigit(text[i + 1]) || text[i + 1] is '+' or '-'))
                {
                    i += 2;
                    while (i < text.Length && char.IsAsciiDigit(text[i]))
                    {
                        i++;
                    }
                }

                var literal = text[start..i];
                if (!double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    throw new ExpressionException($"Número inválido \"{literal}\". Use ponto como separador decimal (ex.: 0.5).", start);
                }

                tokens.Add(new Token(TokenKind.Number, literal, start, number));
                continue;
            }

            if (c == '[')
            {
                var end = text.IndexOf(']', i + 1);
                if (end < 0)
                {
                    throw new ExpressionException("Falta fechar o colchete da variável: ]", i);
                }

                var name = text[(i + 1)..end].Trim();
                if (name.Length == 0)
                {
                    throw new ExpressionException("Nome de variável vazio entre colchetes.", i);
                }

                tokens.Add(new Token(TokenKind.Reference, name, i));
                i = end + 1;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Identifier, text[start..i], start));
                continue;
            }

            var two = i + 1 < text.Length ? text.Substring(i, 2) : null;
            if (two is "<=" or ">=" or "==" or "!=" or "<>" or "&&" or "||")
            {
                tokens.Add(new Token(TokenKind.Operator, two == "<>" ? "!=" : two, i));
                i += 2;
                continue;
            }

            switch (c)
            {
                case '+' or '-' or '*' or '/' or '%' or '^' or '<' or '>' or '!':
                    tokens.Add(new Token(TokenKind.Operator, c.ToString(), i));
                    break;
                case '=':
                    tokens.Add(new Token(TokenKind.Operator, "==", i));
                    break;
                case '(':
                    tokens.Add(new Token(TokenKind.LeftParen, "(", i));
                    break;
                case ')':
                    tokens.Add(new Token(TokenKind.RightParen, ")", i));
                    break;
                case ',' or ';':
                    tokens.Add(new Token(TokenKind.Separator, c.ToString(), i));
                    break;
                default:
                    throw new ExpressionException($"Caractere inesperado \"{c}\". Variáveis vão entre colchetes, ex.: [Temperatura].", i);
            }

            i++;
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
        return tokens;
    }

    // ---------------------------------------------------------------- sintaxe (descida recursiva)

    private sealed class Parser(List<Token> tokens)
    {
        private int _index;
        private int _depth;

        private Token Current => tokens[_index];

        public ExprNode ParseAll()
        {
            var node = ParseOr();
            if (Current.Kind != TokenKind.End)
            {
                throw new ExpressionException($"Trecho inesperado \"{Current.Text}\". Falta um operador?", Current.Position);
            }

            return node;
        }

        private ExprNode ParseOr()
        {
            var left = ParseAnd();
            while (IsOperator("||") || IsWord("ou", "or"))
            {
                var pos = Next().Position;
                left = new BinaryNode("||", left, ParseAnd(), pos);
            }

            return left;
        }

        private ExprNode ParseAnd()
        {
            var left = ParseEquality();
            while (IsOperator("&&") || IsWord("e", "and"))
            {
                var pos = Next().Position;
                left = new BinaryNode("&&", left, ParseEquality(), pos);
            }

            return left;
        }

        private ExprNode ParseEquality()
        {
            var left = ParseComparison();
            while (IsOperator("==") || IsOperator("!="))
            {
                var op = Next();
                left = new BinaryNode(op.Text, left, ParseComparison(), op.Position);
            }

            return left;
        }

        private ExprNode ParseComparison()
        {
            var left = ParseAdditive();
            while (IsOperator("<") || IsOperator("<=") || IsOperator(">") || IsOperator(">="))
            {
                var op = Next();
                left = new BinaryNode(op.Text, left, ParseAdditive(), op.Position);
            }

            return left;
        }

        private ExprNode ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (IsOperator("+") || IsOperator("-"))
            {
                var op = Next();
                left = new BinaryNode(op.Text, left, ParseMultiplicative(), op.Position);
            }

            return left;
        }

        private ExprNode ParseMultiplicative()
        {
            var left = ParsePower();
            while (IsOperator("*") || IsOperator("/") || IsOperator("%"))
            {
                var op = Next();
                left = new BinaryNode(op.Text, left, ParsePower(), op.Position);
            }

            return left;
        }

        private ExprNode ParsePower()
        {
            var left = ParseUnary();
            if (IsOperator("^"))
            {
                var op = Next();
                return new BinaryNode("^", left, ParsePower(), op.Position); // associativo à direita: 2^3^2 = 2^9
            }

            return left;
        }

        private ExprNode ParseUnary()
        {
            if (IsOperator("-") || IsOperator("+") || IsOperator("!") || IsWord("nao", "não", "not"))
            {
                var op = Next();
                Enter(op.Position);
                var operand = ParseUnary();
                _depth--;
                return new UnaryNode(op.Kind == TokenKind.Identifier ? "!" : op.Text, operand, op.Position);
            }

            return ParsePrimary();
        }

        private ExprNode ParsePrimary()
        {
            var token = Current;
            switch (token.Kind)
            {
                case TokenKind.Number:
                    Next();
                    return new NumberNode(token.Number, token.Position);
                case TokenKind.Reference:
                    Next();
                    return new ReferenceNode(token.Text, token.Position);
                case TokenKind.LeftParen:
                    Next();
                    Enter(token.Position);
                    var inner = ParseOr();
                    _depth--;
                    Expect(TokenKind.RightParen, "Falta fechar o parêntese: )");
                    return inner;
                case TokenKind.Identifier:
                    return ParseIdentifier();
                case TokenKind.End:
                    throw new ExpressionException("A expressão terminou antes do esperado.", token.Position);
                default:
                    throw new ExpressionException($"\"{token.Text}\" fora do lugar.", token.Position);
            }
        }

        private ExprNode ParseIdentifier()
        {
            var token = Next();
            var word = token.Text;
            if (word.Equals("verdadeiro", StringComparison.OrdinalIgnoreCase) || word.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return new NumberNode(1, token.Position);
            }

            if (word.Equals("falso", StringComparison.OrdinalIgnoreCase) || word.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return new NumberNode(0, token.Position);
            }

            if (word.Equals("pi", StringComparison.OrdinalIgnoreCase))
            {
                return new NumberNode(Math.PI, token.Position);
            }

            if (!Functions.TryGetValue(word, out var signature))
            {
                throw new ExpressionException($"Função desconhecida \"{word}\". Variáveis vão entre colchetes, ex.: [{word}].", token.Position);
            }

            Expect(TokenKind.LeftParen, $"Depois de {word} vem \"(\".");
            Enter(token.Position);
            var args = new List<ExprNode>();
            if (Current.Kind != TokenKind.RightParen)
            {
                args.Add(ParseOr());
                while (Current.Kind == TokenKind.Separator)
                {
                    Next();
                    args.Add(ParseOr());
                }
            }

            _depth--;
            Expect(TokenKind.RightParen, $"Falta fechar o parêntese de {word}( ).");
            if (args.Count < signature.Min || (signature.Max >= 0 && args.Count > signature.Max))
            {
                throw new ExpressionException($"Argumentos errados em {word}: uso {signature.Help}.", token.Position);
            }

            return new CallNode(word.ToLowerInvariant(), args, token.Position);
        }

        private void Enter(int position)
        {
            if (++_depth > MaxDepth)
            {
                throw new ExpressionException($"Expressão aninhada demais (máximo {MaxDepth} níveis).", position);
            }
        }

        private bool IsOperator(string op) => Current.Kind == TokenKind.Operator && Current.Text == op;

        private bool IsWord(params string[] words) =>
            Current.Kind == TokenKind.Identifier && words.Any(w => w.Equals(Current.Text, StringComparison.OrdinalIgnoreCase));

        private Token Next() => tokens[_index++];

        private void Expect(TokenKind kind, string message)
        {
            if (Current.Kind != kind)
            {
                throw new ExpressionException(message, Current.Position);
            }

            Next();
        }
    }

    // ---------------------------------------------------------------- avaliação

    private sealed class CalculationFailure(string message, DataQuality quality) : Exception(message)
    {
        public DataQuality Quality { get; } = quality;
    }

    private sealed class EvalState(ICalculationContext context)
    {
        private int _statefulIndex;

        public DataQuality Quality { get; private set; } = DataQuality.Good;

        public string? Note { get; private set; }

        public double Eval(ExprNode node, int depth) => node switch
        {
            NumberNode n => n.Value,
            ReferenceNode r => Read(r),
            UnaryNode u => u.Operator switch
            {
                "-" => -Eval(u.Operand, depth + 1),
                "+" => Eval(u.Operand, depth + 1),
                _ => Truth(Eval(u.Operand, depth + 1)) ? 0 : 1,
            },
            BinaryNode b => Binary(b, depth),
            CallNode c => Call(c, depth),
            _ => throw new CalculationFailure("Nó de expressão desconhecido.", DataQuality.Bad),
        };

        private double Read(ReferenceNode reference)
        {
            var input = context.Read(reference.Name);
            if (input.Value is not { } value || input.Quality is DataQuality.Bad or DataQuality.Disconnected or DataQuality.Waiting or DataQuality.Disabled)
            {
                var why = input.Quality switch
                {
                    DataQuality.Waiting => "aguardando a primeira leitura",
                    DataQuality.Disconnected => "dispositivo desconectado",
                    DataQuality.Disabled => "desabilitada",
                    _ when input.Value is null => "sem valor",
                    _ => "leitura ruim",
                };
                throw new CalculationFailure($"[{reference.Name}]: {why}.", input.Quality == DataQuality.Disconnected ? DataQuality.Disconnected : DataQuality.Bad);
            }

            if (input.Quality is DataQuality.Stale or DataQuality.Uncertain && Quality == DataQuality.Good)
            {
                Quality = DataQuality.Uncertain;
                Note = $"[{reference.Name}] com qualidade {(input.Quality == DataQuality.Stale ? "STALE" : "UNCERTAIN")}.";
            }

            return value;
        }

        private double Binary(BinaryNode b, int depth)
        {
            if (b.Operator == "&&")
            {
                return Truth(Eval(b.Left, depth + 1)) && Truth(Eval(b.Right, depth + 1)) ? 1 : 0;
            }

            if (b.Operator == "||")
            {
                return Truth(Eval(b.Left, depth + 1)) || Truth(Eval(b.Right, depth + 1)) ? 1 : 0;
            }

            var left = Eval(b.Left, depth + 1);
            var right = Eval(b.Right, depth + 1);
            return b.Operator switch
            {
                "+" => left + right,
                "-" => left - right,
                "*" => left * right,
                "/" => right == 0 ? throw new CalculationFailure("Divisão por zero.", DataQuality.Bad) : left / right,
                "%" => right == 0 ? throw new CalculationFailure("Resto de divisão por zero.", DataQuality.Bad) : left % right,
                "^" => Math.Pow(left, right),
                "<" => left < right ? 1 : 0,
                "<=" => left <= right ? 1 : 0,
                ">" => left > right ? 1 : 0,
                ">=" => left >= right ? 1 : 0,
                "==" => Math.Abs(left - right) < 1e-9 ? 1 : 0,
                "!=" => Math.Abs(left - right) >= 1e-9 ? 1 : 0,
                _ => throw new CalculationFailure($"Operador {b.Operator} desconhecido.", DataQuality.Bad),
            };
        }

        private double Call(CallNode c, int depth)
        {
            switch (c.Function)
            {
                case "se" or "if":
                    return Truth(Eval(c.Arguments[0], depth + 1)) ? Eval(c.Arguments[1], depth + 1) : Eval(c.Arguments[2], depth + 1);
                case "contador" or "counter":
                {
                    var key = $"c{_statefulIndex++}";
                    var current = Truth(Eval(c.Arguments[0], depth + 1));
                    var count = context.State.Get(key + ".n");
                    if (current && context.State.Get(key + ".last") == 0 && context.State.Has(key + ".last"))
                    {
                        count++;
                    }

                    context.State.Set(key + ".last", current ? 1 : 0);
                    context.State.Set(key + ".n", count);
                    return count;
                }

                case "horimetro" or "hourmeter":
                {
                    var key = $"h{_statefulIndex++}";
                    var current = Truth(Eval(c.Arguments[0], depth + 1));
                    var hours = context.State.Get(key + ".h");
                    var nowTicks = context.Now.UtcTicks;
                    if (context.State.Get(key + ".on") == 1 && context.State.Has(key + ".t"))
                    {
                        var elapsed = TimeSpan.FromTicks(Math.Max(0, nowTicks - (long)context.State.Get(key + ".t")));
                        hours += Math.Min(elapsed.TotalHours, 1); // um intervalo enorme (serviço parado) não conta como ligado
                    }

                    context.State.Set(key + ".on", current ? 1 : 0);
                    context.State.Set(key + ".t", nowTicks);
                    context.State.Set(key + ".h", hours);
                    return hours;
                }
            }

            var args = c.Arguments.Select(a => Eval(a, depth + 1)).ToArray();
            return c.Function switch
            {
                "min" => args.Min(),
                "max" => args.Max(),
                "media" or "avg" => args.Average(),
                "soma" or "sum" => args.Sum(),
                "abs" => Math.Abs(args[0]),
                "arred" or "round" => Math.Round(args[0], args.Length > 1 ? (int)Math.Clamp(args[1], 0, 15) : 0, MidpointRounding.AwayFromZero),
                "raiz" or "sqrt" => args[0] < 0 ? throw new CalculationFailure("Raiz de número negativo.", DataQuality.Bad) : Math.Sqrt(args[0]),
                "pot" or "pow" => Math.Pow(args[0], args[1]),
                "piso" or "floor" => Math.Floor(args[0]),
                "teto" or "ceil" => Math.Ceiling(args[0]),
                "limitar" or "clamp" => args[1] > args[2] ? throw new CalculationFailure("limitar: o mínimo é maior que o máximo.", DataQuality.Bad) : Math.Clamp(args[0], args[1], args[2]),
                _ => throw new CalculationFailure($"Função {c.Function} desconhecida.", DataQuality.Bad),
            };
        }

        private static bool Truth(double value) => Math.Abs(value) > 1e-9;
    }
}

/// <summary>Valor lido para a expressão: número (booleanos como 1/0) e qualidade.</summary>
public readonly record struct CalculationInput(double? Value, DataQuality Quality);

/// <summary>Estado de contadores e horímetros entre avaliações (persistido pelo motor).</summary>
public interface ICalculationState
{
    bool Has(string key);

    double Get(string key);

    void Set(string key, double value);
}

public interface ICalculationContext
{
    DateTimeOffset Now { get; }

    ICalculationState State { get; }

    CalculationInput Read(string reference);
}

public sealed record CalculationResult(double? Value, DataQuality Quality, string? Message)
{
    public bool IsSuccess => Value is not null;

    public static CalculationResult Fail(string message, DataQuality quality) => new(null, quality, message);
}

/// <summary>Estado em memória, serializável como dicionário.</summary>
public sealed class CalculationState : ICalculationState
{
    private readonly Dictionary<string, double> _values;

    public CalculationState(IDictionary<string, double>? values = null) => _values = values is null ? [] : new(values);

    public IReadOnlyDictionary<string, double> Values => _values;

    public bool Has(string key) => _values.ContainsKey(key);

    public double Get(string key) => _values.GetValueOrDefault(key);

    public void Set(string key, double value) => _values[key] = value;
}

/// <summary>Formata a posição de um erro para a interface: "…[Temp] * * 2" com marcador.</summary>
public static class ExpressionErrorFormatter
{
    public static string Describe(string text, ExpressionException error)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(error);
        var position = Math.Clamp(error.Position, 0, text.Length);
        var sb = new StringBuilder(error.Message);
        sb.Append(" (posição ").Append((position + 1).ToString(CultureInfo.InvariantCulture)).Append(')');
        return sb.ToString();
    }
}
