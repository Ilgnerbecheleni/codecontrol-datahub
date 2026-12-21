namespace CodeControl.Core.Common;

/// <summary>
/// Resultado de uma operação que pode falhar por regra de negócio.
/// Carrega uma lista de erros para que a validação reporte todos os problemas de uma vez.
/// (Portado da etapa (d) do backend anterior, ver legacy/decisions.md.)
/// </summary>
public class Result
{
    protected Result(IReadOnlyList<Error> errors) => Errors = errors;

    public IReadOnlyList<Error> Errors { get; }

    public bool IsSuccess => Errors.Count == 0;

    public bool IsFailure => !IsSuccess;

    /// <summary>Mensagens dos erros, uma por linha, para exibição.</summary>
    public string ErrorMessage => string.Join(Environment.NewLine, Errors.Select(e => e.Message));

    public static Result Success() => new([]);

    public static Result Failure(params IEnumerable<Error> errors) => new(EnsureNotEmpty(errors));

    public static Result FromErrors(IEnumerable<Error> errors)
    {
        var list = errors.ToList();
        return list.Count == 0 ? Success() : new Result(list);
    }

    public static implicit operator Result(Error error) => Failure(error);

    protected static List<Error> EnsureNotEmpty(IEnumerable<Error> errors)
    {
        var list = errors.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("Uma falha precisa de pelo menos um erro.", nameof(errors));
        }

        return list;
    }
}

public sealed class Result<T> : Result
{
    private readonly T? _value;

    private Result(T? value, IReadOnlyList<Error> errors)
        : base(errors) => _value = value;

    /// <summary>O valor. Lança se o resultado for uma falha, para não mascarar erros.</summary>
    public T Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException("Não há valor em um resultado de falha.");

    public static Result<T> Success(T value) => new(value, []);

    public static new Result<T> Failure(params IEnumerable<Error> errors) => new(default, EnsureNotEmpty(errors));

    public static implicit operator Result<T>(T value) => Success(value);

    public static implicit operator Result<T>(Error error) => Failure(error);
}
