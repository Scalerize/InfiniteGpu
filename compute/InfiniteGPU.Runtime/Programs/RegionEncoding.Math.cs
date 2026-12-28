using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private static void RegisterMath(Dictionary<Type, Entry> entries)
    {
        Add<BitTransform>(entries, 11,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.ShiftRight); w.Put(x.Arithmetic); },
            static r => new BitTransform(r.Choice<OperationKind>(), r.Boolean(), r.Boolean()));
        Add<DenseContraction>(entries, 24,
            static (w, x) => { w.Choice(x.Kind); w.Maybe(x.Axis); },
            static r => new DenseContraction(r.Choice<OperationKind>(), r.OptionalLong()));
        Add<EinsteinSum>(entries, 26,
            static (w, x) => { w.Text(x.Equation.Expression); },
            static r => new EinsteinSum(r.Text()));
        Add<FiniteDifference>(entries, 31,
            static (w, x) => { w.Put(x.Axis); w.Put(x.EdgeOrder); w.Maybe(x.Spacing); },
            static r => new FiniteDifference(r.Int(), r.Int(), r.OptionalFloat()));
        Add<Gemm>(entries, 36,
            static (w, x) => { w.Put(x.TransposeLeft); w.Put(x.TransposeRight); w.Put(x.HasBias); w.Put(x.Alpha);
                w.Put(x.Beta); },
            static r => new Gemm(r.Boolean(), r.Boolean(), r.Boolean(), r.Single(), r.Single()));
        Add<LogOdds>(entries, 46,
            static (w, x) => { w.Maybe(x.Epsilon); },
            static r => new LogOdds(r.OptionalFloat()));
        Add<MatrixDiagonal>(entries, 49,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Offset); w.Put(x.RowAxis); w.Put(x.ColumnAxis);
                w.Longs(x.MatrixShape); w.Put(x.FlattenInput); },
            static r => new MatrixDiagonal(r.Choice<OperationKind>(), r.Long(), r.Long(), r.Long(), r.Longs(),
                r.Boolean()));
        Add<MatrixPower>(entries, 50,
            static (w, x) => { w.Put((long)x.Exponent); },
            static r => new MatrixPower(r.Long()));
        Add<MelFilterBank>(entries, 52,
            static (w, x) => { w.Put(x.Bands); w.Put(x.Length); w.Put(x.Rate); w.Put(x.Lower); w.Put(x.Upper); },
            static r => new MelFilterBank(r.Int(), r.Int(), r.Int(), r.Single(), r.Single()));
        Add<NonFiniteReplacement>(entries, 54,
            static (w, x) => { w.Put(x.NaN); w.Put(x.PositiveInfinity); w.Put(x.NegativeInfinity); },
            static r => new NonFiniteReplacement(r.Single(), r.Single(), r.Single()));
        Add<NumericMask>(entries, 56,
            static (w, x) => { w.Choice(x.Predicate); },
            static r => new NumericMask(r.Choice<OperationKind>()));
        Add<OrthogonalPolynomial>(entries, 58,
            static (w, x) => { w.Choice(x.Family); w.Maybe(x.Degree); },
            static r => new OrthogonalPolynomial(r.Choice<PolynomialFamily>(), r.OptionalInt()));
        Add<PowerBasis>(entries, 61,
            static (w, x) => { w.Put((long)x.Columns); w.Put(x.Ascending); },
            static r => new PowerBasis(r.Long(), r.Boolean()));
        Add<ScaledAddition>(entries, 75,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Scale); w.Put(x.ScaleSlot); w.Put(x.ScaleCount); },
            static r => new ScaledAddition(r.Choice<OperationKind>(), r.Single(), r.Int(), r.Int()));
        Add<SetMembership>(entries, 79,
            static (w, x) => { w.Put(x.Invert); },
            static r => new SetMembership(r.Boolean()));
        Add<SignedInfinity>(entries, 82,
            static (w, x) => { w.Put(x.Positive); },
            static r => new SignedInfinity(r.Boolean()));
        Add<TensorConversion>(entries, 90,
            static (w, x) => { w.MaybeType(x.Target); },
            static r => new TensorConversion(r.OptionalType()));
        Add<TensorLiteral>(entries, 92,
            static (w, x) => { w.Choice(x.Type); w.Longs(x.Dimensions); w.Bytes(x.Data.AsSpan()); },
            static r => new TensorLiteral(r.Choice<ScalarType>(), r.Longs(), r.Bytes()));
        Add<TensorOperation>(entries, 93,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.RequireEqualShapes); },
            static r => new TensorOperation(r.Choice<OperationKind>(), r.Boolean()));
        Add<Triangle>(entries, 100,
            static (w, x) => { w.Put(x.Upper); w.Put(x.Diagonal); },
            static r => new Triangle(r.Boolean(), r.Long()));
        Add<ValueThreshold>(entries, 101,
            static (w, x) => { w.Put(x.Limit); w.Put(x.Value); },
            static r => new ValueThreshold(r.Single(), r.Single()));
    }
}
