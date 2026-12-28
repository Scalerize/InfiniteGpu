using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;
using static InfiniteGPU.Compute.Operators.ScalarFunction;
using V = InfiniteGPU.Compute.Operators.ScalarValue;

namespace InfiniteGPU.RuntimeTests;

public sealed class ScalarMathTests
{
    [Fact]
    public void ThePinnedNumericSurfaceHasNoTensorOrMutablePort()
    {
        foreach (var (name, overload) in AtenOperations.ScalarSignatures)
        {
            var schema = AtenOperations.Resolve(name, overload)!;
            Assert.NotNull(AtenOperations.ScalarKind(schema));
            Assert.Null(AtenOperations.Kind(schema));
            Assert.Empty(schema.Inputs);
            Assert.False(schema.WritesState);
            Assert.Null(AtenOperations.ScalarKind(schema with { }));
        }
        var add = AtenOperations.Resolve("add", "int")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindScalar(add, [new V(5d), new V(2L)]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindScalar(add, [new V(1L)]));
        Assert.Null(AtenOperations.ScalarKind(AtenOperations.Resolve("add", "Tensor")!));
    }

    [Fact]
    public void GenericUnaryOverloadsApplyTheirResultTypeOnlyAfterEvaluation()
    {
        const double x = .750000017;
        var typed = AtenOperations.BindScalar(AtenOperations.Resolve("acos", "float")!, [new V(x)]);
        var scalar = AtenOperations.BindScalar(AtenOperations.Resolve("acos", "Scalar")!, [new V(x)]);
        Assert.Equal(Math.Acos(x), ScalarMath.Evaluate(typed, [new V(x)]).First.Real);
        Assert.Equal((double)(float)Math.Acos(x), ScalarMath.Evaluate(scalar, [new V(x)]).First.Real);
        var floor = AtenOperations.BindScalar(AtenOperations.Resolve("floor", "Scalar")!, [new V(x)]);
        Assert.Equal(0, ScalarMath.Evaluate(floor, [new V(x)]).First.Integer);
        Assert.Throws<OverflowException>(() => ScalarMath.Evaluate(floor, [new V(1e12)]));
    }

    [Fact]
    public void LongIndicesPreserveExactOrderingAndCheckedArithmetic()
    {
        const long exact = 1L << 59;
        Assert.False(Evaluate(Equal, exact, exact + 1).First.Boolean);
        Assert.True(Evaluate(Less, exact, exact + 1).First.Boolean);
        Assert.Equal(exact + 1, Evaluate(Add, exact, 1).First.Integer);
        Assert.Equal(-6, Evaluate(ScalarFunction.Index, 3, 0, -2).First.Integer);
        Assert.Equal(4, Evaluate(RangeLength, 10, -1, -3).First.Integer);
        Assert.Equal(0, Evaluate(RangeLength, 3, 8, -1).First.Integer);
        Assert.Equal(2, Evaluate(RangeLength, long.MaxValue, long.MinValue, long.MinValue).First.Integer);
        Assert.Equal(1L << 62, Evaluate(IntegerPower, 2, 62).First.Integer);
        Assert.Throws<OverflowException>(() => Evaluate(IntegerPower, 2, 63));
        Assert.Throws<OverflowException>(() => Evaluate(Add, long.MaxValue, 1));
        Assert.Throws<NotSupportedException>(() => Evaluate(RangeLength, 0, 100, 0));
        Assert.Throws<NotSupportedException>(() => Evaluate(LeftShift, 1, 64));
        Assert.Throws<NotSupportedException>(() => Evaluate(Factorial, long.MaxValue));
    }

    [Theory]
    [InlineData(-7, 3, -3, 2)]
    [InlineData(7, -3, -3, -2)]
    [InlineData(-6, 3, -2, 0)]
    public void DivisionKeepsTheDivisorSign(long x, long y, long quotient, long remainder)
    {
        var result = Evaluate(DivideRemainder, x, y);
        Assert.Equal(quotient, result.First.Integer);
        Assert.Equal(remainder, result.Second!.Value.Integer);
        Assert.Equal(x / y, Evaluate(TruncateDivision, x, y).First.Integer);
        Assert.Equal(quotient, Evaluate(FloorDivide, x, y).First.Integer);
        Assert.Equal(remainder, Evaluate(Remainder, x, y).First.Integer);
        Assert.Throws<NotSupportedException>(() => Evaluate(DivideRemainder, x, 0));
    }

    [Fact]
    public void TheHostPreservesSignedZerosAndClassifiesComplexValues()
    {
        var tiny = new V(double.Epsilon);
        var pair = ScalarMath.Evaluate(SplitExponent, [tiny]);
        Assert.Equal(.5, pair.First.Real);
        Assert.Equal(-1073, pair.Second!.Value.Integer);
        Assert.Equal(tiny, ScalarMath.Evaluate(Scale, [pair.First, pair.Second!.Value]).First);
        var fraction = ScalarMath.Evaluate(SplitFraction, [new V(-2d)]);
        Assert.True(double.IsNegative(fraction.First.Real));
        Assert.Equal(-2, fraction.Second!.Value.Real);
        var test = new V(new System.Numerics.Complex(double.NaN, .5));
        Assert.True(ScalarMath.Evaluate(IsNaN, [test]).First.Boolean);
        Assert.False(ScalarMath.Evaluate(IsFinite, [test]).First.Boolean);
        Assert.Throws<InvalidOperationException>(() => test.Real);
    }

    [Fact]
    public void NormalTailsRemainNonzeroAndGammaHandlesNegativeAndLargeValues()
    {
        static double Run(ScalarFunction f, double x) => ScalarMath.Evaluate(f, [new V(x)]).First.Real;
        Assert.Equal(1, Run(Erf, 10));
        Assert.InRange(Run(Erfc, 10) / 2.088487583762545e-45, 1 - 2e-14, 1 + 2e-14);
        Assert.InRange(Run(Erfc, 26) / 5.663192408856143e-296, 1 - 2e-14, 1 + 2e-14);
        Assert.InRange(Math.Abs(Run(Erf, 1.25) + Run(Erfc, 1.25) - 1), 0, 1e-14);
        Assert.Equal(-2 * Math.Sqrt(Math.PI), Run(Gamma, -.5), 12);
        Assert.Equal(Math.Sqrt(Math.PI), Run(Gamma, .5), 12);
        Assert.True(double.IsFinite(Run(LogGamma, 200)));
        Assert.True(double.IsPositiveInfinity(Run(Gamma, 200)));
        Assert.True(double.IsNaN(Run(Gamma, -3)));
    }

    private static ScalarResult Evaluate(ScalarFunction f, params long[] args) =>
        ScalarMath.Evaluate(f, Array.ConvertAll(args, n => new V(n)));
}
