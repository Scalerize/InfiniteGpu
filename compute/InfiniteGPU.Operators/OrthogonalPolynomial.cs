namespace InfiniteGPU.Compute.Operators;

public enum PolynomialFamily
{
    ChebyshevT, ChebyshevU, ChebyshevV, ChebyshevW,
    ShiftedChebyshevT, ShiftedChebyshevU, ShiftedChebyshevV, ShiftedChebyshevW,
    Legendre, Laguerre, HermiteH, HermiteHe
}

/// <summary>One argument with a known degree or two broadcast operands (x, degree).
/// The finite bound limits the number of unrolled terms and temporary values.</summary>
public sealed record OrthogonalPolynomial : PortableOperation
{
    public const int MaximumDegree = 8;
    public PolynomialFamily Family { get; }
    public int? Degree { get; }
    public bool Shifted => Family is >= PolynomialFamily.ShiftedChebyshevT and <= PolynomialFamily.ShiftedChebyshevW;
    public PolynomialFamily Basis => Family switch
    {
        PolynomialFamily.ShiftedChebyshevT => PolynomialFamily.ChebyshevT,
        PolynomialFamily.ShiftedChebyshevU => PolynomialFamily.ChebyshevU,
        PolynomialFamily.ShiftedChebyshevV => PolynomialFamily.ChebyshevV,
        PolynomialFamily.ShiftedChebyshevW => PolynomialFamily.ChebyshevW,
        _ => Family
    };

    public OrthogonalPolynomial(PolynomialFamily family, int? degree = null) : base(OperationKind.OrthogonalPolynomial)
    {
        if (!Enum.IsDefined(family)) throw new ArgumentOutOfRangeException(nameof(family));
        if (degree.HasValue) ValidateDegree(degree.Value);
        Family = family;
        Degree = degree;
    }

    public static void ValidateDegree(double degree)
    {
        if (!(degree >= 0 && degree <= MaximumDegree && degree == Math.Truncate(degree)))
            throw new InvalidDataException($"Polynomial degrees must be integers between 0 and {MaximumDegree}.");
    }

    public override bool Accepts(int inputs) => inputs == (Degree.HasValue ? 1 : 2);
}
