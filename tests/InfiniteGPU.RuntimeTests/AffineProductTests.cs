using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class AffineProductTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Left = F(2, 2, 2), Right = F(2, 2, 3);
    private static readonly AffineProduct Sum = new(OperationKind.AddBatchSum, .5f, -.25f);

    [Fact]
    public void BudgetIncludesBatchBeforeReductionAndBothScaledBuffers()
    {
        const long required = 32 + 48 + 12 + 24 + 8 + 48 + 24 + 4 + 24 + 4 + 12;
        var region = Program(Sum, [Left, Right, F(3)], required);
        Assert.Equal(required, region.TensorBytes);
        Assert.Equal(69L, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Program(Sum, [Left, Right, F(3)], required - 1));
        var model = RegionModel.Compile(region, default);
        Assert.Equal(new[] { "MatMul", "ReduceSum", "Mul", "Mul", "Add" },
            ModelProto.Parser.ParseFrom(model).Graph.Node.Select(n => n.OpType));
        PortableRoundTrip.Check(region, model);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(model, default));
    }

    [Fact]
    public void RejectsImplicitBatchBroadcastAndOverflowOfIntermediateMatrices()
    {
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(Sum, [Left, F(1, 2, 3), F(3)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(Sum, [Left, Right, F(2, 2, 3)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(Sum, [Left, F(2, 1, 3), F(3)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(Sum, [F(65536, 128, 1), F(65536, 1, 128), F(128)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AffineProduct(OperationKind.OuterProduct),
            [F(3, 1), F(4)]));
        Assert.Throws<InvalidDataException>(() => new AffineProduct(OperationKind.OuterProduct, 2));
        Assert.Throws<InvalidDataException>(() => new AffineProduct(OperationKind.AddMatrixVector, float.NaN));
        Assert.Throws<InvalidDataException>(() => new AffineProduct(OperationKind.AddBatchProduct, beta: float.PositiveInfinity));
    }

    [Fact]
    public void BroadcastAndZeroBetaCompareOnCpuAndEachStrictlyAvailableGpuKernel()
    {
        byte[] left = B(1, 2, -1, 3, 0, 2, 4, -1), right = B(1, 2, -1, 3, 4, 0, 1, 2, 3, 2, 1, -1);
        Check(Sum, [Left, Right, F(3)], [left, right, B(4, -8, 2)], [4.5f, 8, -2, 4, 10.5f, 6.5f]);
        Check(new AffineProduct(OperationKind.AddBatchProduct, beta: 0), [Left, Right, F(3)],
            [left, right, B(float.NaN, float.NegativeInfinity, float.PositiveInfinity)],
            [7, 10, -1, 8, 10, 1, 4, 2, -2, 2, 7, 13]);
        Check(new AffineProduct(OperationKind.OuterProduct), [F(2), F(3)], [B(-2, 3), B(4, .5f, 6)],
            [-8, -1, -12, 12, 1.5f, 18]);
        Check(new AffineProduct(OperationKind.AddOuterProduct), [F(2), F(3), F(3)],
            [B(-2, 3), B(4, .5f, 6), B(1, 2, 3)], [-7, 1, -9, 13, 3.5f, 21]);
        Check(new AffineProduct(OperationKind.AddMatrixVector), [F(2, 2), F(2), F()],
            [B(1, 2, -1, 3), B(2, 3), B(3)], [11, 10]);
    }

    [Fact]
    public void OneDimensionalOperandsPreserveTheDirectionOfTheProduct()
    {
        var product = new TensorOperation(OperationKind.MatMul);
        Check(product, [F(2, 2), F(2)], [B(1, 2, -1, 3), B(2, 3)], [8, 7]);
        Check(product, [F(2), F(2, 2)], [B(2, 3), B(1, 2, -1, 3)], [-1, 13]);
        Check(product, [F(2), F(2)], [B(2, 3), B(4, 5)], [23]);
        Check(product, [F(2, 3), F(3)], [B(1, 2, 3, -1, 3, 4), B(2, 3, -4)], [-4, -9]);
        Check(product, [F(2, 2, 2), F(2)], [B(1, 2, -1, 3, 0, 2, 4, -1), B(2, 3)], [8, 7, 6, 5]);
        Check(product, [F(2), F(2, 2, 2)], [B(2, 3), B(1, 2, -1, 3, 0, 2, 4, -1)], [-1, 13, 12, 1]);
        const long budget = 8 + 8 + 4 + 8 + 8 + 4 + 4 * sizeof(long);
        var dot = Program(product, [F(2), F(2)], budget);
        Assert.Equal(budget, dot.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Program(product, [F(2), F(2)], budget - 1));
        var bytes = RegionModel.Compile(dot, default);
        PortableRoundTrip.Check(dot, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        foreach (var inputs in new[] { new[] { F(3), F(3, 2) }, new[] { F(3, 2), F(2) } })
        {
            var vector = Program(product, inputs, 512);
            var graph = RegionModel.Compile(vector, default);
            PortableRoundTrip.Check(vector, graph);
            Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        }
        var matrix = Program(product, [F(2, 2), F(2, 2)], 48);
        var original = PortableRegionGraph.Compile(matrix, default);
        var restored = PortableRegionGraph.Read(original);
        var native = RegionModel.Compile(restored, default);
        Assert.Equal("MatMul", Assert.Single(ModelProto.Parser.ParseFrom(native).Graph.Node).OpType);
        Assert.Equal(48, restored.TensorBytes);
    }

    private void Check(PortableOperation product, TensorSpec[] shapes, byte[][] data, float[] expected)
    {
        var region = Program(product, shapes, 4096);
        using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(B(expected), Assert.Single(cpu.Run(data, default)));
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
        ICompiledRegion session;
        try { session = gpu.Compile(region, default); }
        catch (RegionUnavailableException)
        {
            log.WriteLine($"Strict DirectML declined {product.Kind} before execution.");
            return;
        }
        using (session)
        {
            var actual = Assert.Single(session.Run(data, default));
            log.WriteLine($"{product.Kind} strict DirectML output = {string.Join(", ", MemoryMarshal.Cast<byte, float>(actual).ToArray())}");
            Assert.Equal(B(expected), actual);
            log.WriteLine($"Verified {expected.Length} exact {product.Kind} values on strict DirectML.");
        }
    }

    private static Region Program(PortableOperation product, TensorSpec[] shapes, long budget) =>
        new(shapes, [new(product, [.. Enumerable.Range(0, shapes.Length)])], [shapes.Length], budget);
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] B(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
