using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.LiteRTTests;

internal sealed partial record Fixture(string Name, TensorRegion Region, byte[][] Inputs, float[][] Expected)
{
    private static TensorSpec F(params ReadOnlySpan<long> shape) => new(ScalarType.Float32, shape);
    private static byte[] Data(params ReadOnlySpan<float> data) => MemoryMarshal.AsBytes(data).ToArray();

    internal static IEnumerable<Fixture> All()
    {
        const int n = MatrixCalibration.Dimension;
        var x = new float[n * n];
        var product = new float[x.Length];
        // A non-symmetric matrix catches accidental adjoints and one input used twice catches slot remapping.
        for (int i = 0; i < n; ++i)
        {
            x[i * n + (i + 1) % n] = i % 7 + 1;
            product[i * n + (i + 2) % n] = (i % 7 + 1) * ((i + 1) % n % 7 + 1);
        }
        yield return new("matrix", new([F(n, n)], [new(new TensorOperation(OperationKind.MatMul), [0, 0])],
            [1], 2 * x.Length * sizeof(float)), [Data(x)], [product]);
        yield return new("adjoint", new([F(2, 3), F(2, 3)], [new(new Gemm(false, true, false), [0, 1])],
            [2], 128), [Data(1, 2, 3, 4, 5, 6), Data(1, 0, 1, 0, 2, -1)], [[4, 1, 10, 4]]);
        yield return new("linear", new([F(2, 3), F(2, 3), F(2)], [new(new Gemm(false, true, true), [0, 1, 2])],
            [3], 128), [Data(1, 2, 3, 4, 5, 6), Data(1, 0, 1, 0, 2, -1), Data(.5f, -2)], [[4.5f, -1, 10.5f, 2]]);
        yield return new("reciprocal", new([F(3)], [new(new TensorOperation(OperationKind.Reciprocal), [0])],
            [1], 32), [Data(-4, 2, .5f)], [[-.25f, .5f, 2]]);
        OperationKind[] predicates = [OperationKind.Equal, OperationKind.NotEqual, OperationKind.Greater,
            OperationKind.GreaterOrEqual, OperationKind.Less, OperationKind.LessOrEqual];
        yield return new("masks", new([F(2, 3), F(3)],
            predicates.Select(p => new RegionStep(new NumericMask(p), [0, 1])).ToArray(), [2, 3, 4, 5, 6, 7], 222),
            [Data(float.NaN, 1, -0f, .5f, float.NegativeInfinity, float.PositiveInfinity), Data(.5f, 1, 0)],
            [[0, 1, 1, 1, 0, 0], [1, 0, 0, 0, 1, 1], [0, 0, 0, 0, 0, 1],
             [0, 1, 1, 1, 0, 1], [0, 0, 0, 0, 1, 0], [0, 1, 1, 1, 1, 0]]);
        yield return new("nan", new([F(4), F(4), F(4)], [
            new(new TensorOperation(OperationKind.IsNaN), [0]),
            new(new TensorOperation(OperationKind.Where), [3, 1, 2])], [4], 128),
            [Data(0, float.NaN, float.PositiveInfinity, float.NegativeInfinity), Data(1, 1, 1, 1), Data(0, 0, 0, 0)], [[0, 1, 0, 0]]);
        yield return new("bool_input", new([new(ScalarType.Bool, [4]), F(4), F(4)], [
            new(new TensorOperation(OperationKind.Where), [0, 1, 2])], [3], 128),
            [[1, 0, 0, 1], Data(1, 1, 1, 1), Data(0, 0, 0, 0)], [[1, 0, 0, 1]]);
        yield return new("arithmetic", new([F(2, 3), F(3)], [
            new(new TensorOperation(OperationKind.Add), [0, 1]),
            new(new TensorOperation(OperationKind.Relu), [2]),
            new(new TensorOperation(OperationKind.Mul), [3, 1]),
            new(new Reduction(OperationKind.ReduceMean, [-1], true), [4]),
            new(new Transpose([1, 0]), [4])], [6, 5], 256),
            [Data(-1, 0, 1, 2, -3, 4), Data(2, 3, -2)], [[2, 8, 9, 0, 0, -4], [11f / 3, 4f / 3]]);
        yield return new("select", new([F(2, 2), F(2, 2)], [
            new(new TensorOperation(OperationKind.Greater), [0, 1]),
            new(new TensorOperation(OperationKind.Where), [2, 0, 1])], [3], 128),
            [Data(3, -2, 1, -3), Data(0, -1, 4, -4)], [[3, -1, 4, -3]]);
        yield return new("scalar", new([F(2, 2)], [
            new(new Reduction(OperationKind.ReduceSum, [], false), [0])], [1], 32),
            [Data(1, 2, 3, 4)], [[10]]);
        yield return new("shape", new([F(1, 2)], [
            new(new ShapeTransform(OperationKind.Expand, [2, 2]), [0]),
            new(new ShapeTransform(OperationKind.Reshape, [4]), [1]),
            new(new ActivationOperation(OperationKind.LeakyRelu, .25f), [2])], [3], 128),
            [Data(-8, 3)], [[-2, 3, -2, 3]]);
        yield return new("softmax", new([F(2, 2)], [
            new(new AxisOperation(OperationKind.Softmax, -1), [0]),
            new(new AxisOperation(OperationKind.Concat, 1), [1, 1])], [2], 128),
            [Data(0, MathF.Log(3), 9, 9)], [[.25f, .75f, .25f, .75f, .5f, .5f, .5f, .5f]]);
        yield return new("gelu", new([F(2)], [new(new Gelu(true), [0])], [1], 32),
            [Data(-1, 1)], [[-.158808f, .841192f]]);
        yield return new("broadcast_matmul", new([F(2, 1, 2, 2), F(1, 2, 2, 2)],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], 256),
            [Data(1, 0, 0, 1, 0, 2, 1, 0), Data(1, 2, 3, 4, 5, 6, 7, 8)],
            [[1, 2, 3, 4, 5, 6, 7, 8, 6, 8, 1, 2, 14, 16, 5, 6]]);
        yield return new("views", new([F(2, 2)], [
            new(new TensorOperation(OperationKind.Identity), [0]),
            new(new AxisOperation(OperationKind.Flatten, 0), [1]),
            new(new ShapeTransform(OperationKind.Unsqueeze, [0]), [2]),
            new(new ShapeTransform(OperationKind.Squeeze, [1]), [3]),
            new(new ShapeTransform(OperationKind.Reshape, [2, 2]), [4]),
            new(new AxisOperation(OperationKind.LogSoftmax, -1), [5])], [6], 256),
            [Data(0, MathF.Log(3), 9, 9)], [[MathF.Log(.25f), MathF.Log(.75f), -MathF.Log(2), -MathF.Log(2)]]);
        yield return new("pools", new([F(2, 2, 2)], [
            new(new Reduction(OperationKind.ReduceMax, [0, 2], true), [0]),
            new(new Reduction(OperationKind.ReduceMin, [0, 2], false), [0]),
            new(new Reduction(OperationKind.ReduceProd, [0, 2], false), [0]),
            new(new TensorOperation(OperationKind.GlobalAveragePool), [0]),
            new(new TensorOperation(OperationKind.GlobalMaxPool), [0])], [1, 2, 3, 4, 5], 256),
            [Data(1, 2, 3, 4, 5, 6, 7, 8)], [[6, 8], [1, 3], [60, 672], [1.5f, 3.5f, 5.5f, 7.5f], [2, 4, 6, 8]]);
        yield return Pointwise();
        yield return Predicates();
        foreach (var convolution in Convolutions()) yield return convolution;
        foreach (var fixture in Spatial()) yield return fixture;
        foreach (var fixture in Compositions()) yield return fixture;
    }

    internal static void RejectUnsupported()
    {
        // A composition in another emitter must not imply LiteRT support.
        foreach (var kind in new[] { OperationKind.LogSigmoid, OperationKind.Sinc, OperationKind.Log1P, OperationKind.ExpM1 })
            Reject(new([F(2)], [new(new TensorOperation(kind), [0])], [1], 256));
        Reject(new([F(2)], [new(new LogOdds(.25f), [0])], [1], 256));
        foreach (var kind in new[] { OperationKind.XLogY, OperationKind.XLog1PY })
            Reject(new([F(2)], [new(new TensorOperation(kind), [0, 0])], [1], 256));
        foreach (var kind in new[] { OperationKind.AddCMul, OperationKind.AddCDiv })
            Reject(new([F(2)], [new(new ScaledAddition(kind, scaleCount: 2), [0, 0, 0, 0])], [1], 256));
        foreach (var kind in new[] { OperationKind.GroupNormalization, OperationKind.InstanceNormalization })
            Reject(new([F(1, 2, 2), F(2)], [new(new ChannelNormalization(kind,
                kind == OperationKind.GroupNormalization ? 1 : null, 1e-5f), [0, 1, 1])], [2], 1024));
        Reject(new([F(2, 2)], [new(new SliceOperation(2, [-1], [long.MinValue], [1], [-1]), [0])], [1], 128));
        Reject(new([F(2, 2)], [new(new TensorPadding([1, 0, 0, 1], BorderMode.Wrap), [0])], [1], 128));
        Reject(new([F(2, 2)], [new(new TensorPadding([-1, 0, 0, 1]), [0])], [1], 128));
        Reject(new([F(2, 2)], [new(new NearestResize(2, [2, 2], false), [0])], [1], 128));
        Reject(new([F(1, 1, 2, 2)], [new(new NearestResize(4, [1, 2, 1, 1], false), [0])], [1], 256));
        Reject(new([F(1, 1, 2, 3)], [new(new Pooling(OperationKind.AveragePool, [2, 2], [2, 2],
            [0, 0, 0, 1], [], includePad: true), [0])], [1], 256));
        Reject(new([F(1, 1, 3, 3)], [new(new Pooling(OperationKind.MaxPool, [2, 2], [], [1, 1, 0, 0], []), [0])], [1], 256));
        Reject(new([F(1, 1, 4, 4)], [new(new Pooling(OperationKind.MaxPool, [2, 2], [], [], [2, 2]), [0])], [1], 256));
        Reject(new([F(2, 2)], [new(new CumulativeSum(0, wide: true), [0])], [1], 512));
        foreach (var kind in new[] { OperationKind.LogAddExp, OperationKind.LogAddExp2, OperationKind.Hypot,
            OperationKind.Heaviside, OperationKind.FMin, OperationKind.FMax, OperationKind.Remainder,
            OperationKind.FloorDivide })
            Reject(new([F(2, 2)], [new(new TensorOperation(kind), [0, 0])], [1], 512));
        // A boolean mask and a selection both need scratch values, even when the visible result fits.
        Reject(new([F(4096, 1024)], [new(new TensorOperation(OperationKind.Frac), [0])], [1], 128L << 20));
        Reject(new([F(2)], [new(new ActivationOperation(OperationKind.Elu, .5f), [0])], [1], 32));
        RejectConvolutions(Reject);
        Reject(new([F(1, 1, 1, 1, 1)], [new(new TensorOperation(OperationKind.Identity), [0])], [1], 16));
        static void Reject(TensorRegion program)
        {
            try { Runtime.LiteRT.LiteModel.Compile(program, default); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("A non-equivalent lowering was accepted.");
        }
    }
}
