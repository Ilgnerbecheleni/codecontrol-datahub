namespace CodeControl.Core.Common;

/// <summary>Categoria do erro, usada pela interface para decidir como apresentá-lo.</summary>
public enum ErrorKind
{
    Validation,
    NotFound,
    Conflict,
    Unauthorized,
    Forbidden,
}

/// <summary>Erro de negócio. Falhas esperadas viram <see cref="Error"/>; exceção fica para bug ou falha de infraestrutura.</summary>
/// <param name="Field">Campo relacionado (ex.: "Name"), para a interface destacar o controle certo.</param>
public sealed record Error(string Code, string Message, ErrorKind Kind = ErrorKind.Validation, string? Field = null)
{
    public static Error Validation(string field, string message) => new($"validation.{field}", message, ErrorKind.Validation, field);

    public static Error NotFound(string code, string message) => new(code, message, ErrorKind.NotFound);

    public static Error Conflict(string field, string message) => new($"conflict.{field}", message, ErrorKind.Conflict, field);

    public static Error Unauthorized(string message) => new("auth.unauthorized", message, ErrorKind.Unauthorized);

    public static Error Forbidden(string message) => new("auth.forbidden", message, ErrorKind.Forbidden);
}
