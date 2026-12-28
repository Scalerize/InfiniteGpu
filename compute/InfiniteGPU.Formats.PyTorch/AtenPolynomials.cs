using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

internal static class AtenPolynomials
{
    internal static readonly FrozenDictionary<string, PolynomialFamily> Families =
        new Dictionary<string, PolynomialFamily>(StringComparer.Ordinal)
        {
            ["special_chebyshev_polynomial_t"] = PolynomialFamily.ChebyshevT,
            ["special_chebyshev_polynomial_u"] = PolynomialFamily.ChebyshevU,
            ["special_chebyshev_polynomial_v"] = PolynomialFamily.ChebyshevV,
            ["special_chebyshev_polynomial_w"] = PolynomialFamily.ChebyshevW,
            ["special_shifted_chebyshev_polynomial_t"] = PolynomialFamily.ShiftedChebyshevT,
            ["special_shifted_chebyshev_polynomial_u"] = PolynomialFamily.ShiftedChebyshevU,
            ["special_shifted_chebyshev_polynomial_v"] = PolynomialFamily.ShiftedChebyshevV,
            ["special_shifted_chebyshev_polynomial_w"] = PolynomialFamily.ShiftedChebyshevW,
            ["special_legendre_polynomial_p"] = PolynomialFamily.Legendre,
            ["special_laguerre_polynomial_l"] = PolynomialFamily.Laguerre,
            ["special_hermite_polynomial_h"] = PolynomialFamily.HermiteH,
            ["special_hermite_polynomial_he"] = PolynomialFamily.HermiteHe
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static AtenBinding Bind(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        var family = Families[schema.Name];
        if (inputs.Any(spec => spec.Type != ScalarType.Float32))
            throw new NotSupportedException("The polynomial adapter requires FP32 operands.");
        if (schema.Overload == "n_scalar")
        {
            double degree = args.Number("n", double.NaN);
            OrthogonalPolynomial.ValidateDegree(degree);
            return new(new OrthogonalPolynomial(family, (int)degree), [0], [], inputs[0]);
        }
        var op = new OrthogonalPolynomial(family);
        if (schema.Overload == "x_scalar")
        {
            float value = AtenOperations.FloatLiteral(args.Get("x")!);
            return new(op, [1, 0], [new(ScalarType.Float32, BitConverter.GetBytes(value))], inputs[0]);
        }
        return new(op, [0, 1], [], RegionShapes.Infer(op, [.. inputs]));
    }
}
