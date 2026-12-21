using CodeControl.DataHub.Domain.Common;

namespace CodeControl.DataHub.Domain.Variables;

/// <summary>Conversão linear: valor de engenharia = bruto × Factor + Offset.</summary>
public sealed record Scaling
{
    public static readonly Scaling Identity = new(1, 0);

    private Scaling(double factor, double offset)
    {
        Factor = factor;
        Offset = offset;
    }

    public double Factor { get; }

    public double Offset { get; }

    public bool IsIdentity => Factor == 1 && Offset == 0;

    public static Result<Scaling> Create(double factor, double offset)
    {
        var errors = new List<Error>();
        if (!double.IsFinite(factor) || factor == 0)
        {
            errors.Add(Error.Validation("scaling.factor", "O fator de escala deve ser um número finito diferente de zero."));
        }

        if (!double.IsFinite(offset))
        {
            errors.Add(Error.Validation("scaling.offset", "O offset deve ser um número finito."));
        }

        return errors.Count == 0 ? new Scaling(factor, offset) : Result<Scaling>.Failure(errors);
    }

    public double Apply(double raw) => (raw * Factor) + Offset;

    /// <summary>Inverso de <see cref="Apply"/>, usado na escrita.</summary>
    public double Reverse(double engineeringValue) => (engineeringValue - Offset) / Factor;
}
