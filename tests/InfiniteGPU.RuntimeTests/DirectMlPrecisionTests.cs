using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.TestHost;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DirectMlPrecisionTests
{
    [Theory]
    [InlineData(OperationKind.Asin, 5, 1, 1)]
    [InlineData(OperationKind.Atan, 1, 1, 0)]
    [InlineData(OperationKind.Asinh, 6, 2, 3)]
    public void InverseFunctionsPreserveDomainsAndExceptionalValues(OperationKind kind, int floats, int masks, int constants)
    {
        float[] x = [.. Enumerable.Range(-8192, 16385).Select(i => i / 8192f),
            float.BitIncrement(-1f), float.BitDecrement(1f), float.BitDecrement(-1f), float.BitIncrement(1f),
            float.NaN, float.NegativeInfinity, float.PositiveInfinity, float.MaxValue, float.MinValue,
            1.01f, -1.01f, -0f, -1e-8f, 1e-8f, -1024, 1024, -65536, 65536, -1e20f, 1e20f];
        Func<float, float> reference = kind switch
        {
            OperationKind.Asin => MathF.Asin, OperationKind.Atan => MathF.Atan,
            OperationKind.Asinh => MathF.Asinh, _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var shape = new TensorSpec(ScalarType.Float32, [x.Length]);
        var expected = MemoryMarshal.AsBytes(x.Select(reference).ToArray().AsSpan()).ToArray();
        byte[][] data = [MemoryMarshal.AsBytes(x.AsSpan()).ToArray()];
        var budget = (2 + floats) * shape.Bytes + masks * x.Length + constants * sizeof(float);
        Region Program(long limit) => new([shape], [new(new TensorOperation(kind), [0])], [1], limit);
        Assert.Throws<InvalidDataException>(() => Program(budget - 1));
        var region = Program(budget);
        Assert.Equal(budget, region.TensorBytes);
        var original = RegionModel.Compile(region, default);
        var directMl = RegionModel.Compile(region, default, directMl: true);
        Assert.Equal(kind.ToString(), Assert.Single(ModelProto.Parser.ParseFrom(original).Graph.Node).OpType);
        var graph = ModelProto.Parser.ParseFrom(directMl).Graph;
        Assert.Equal(floats + masks + 1, graph.Node.Count);
        Assert.Equal(constants, graph.Initializer.Count);
        Assert.Equal(original, RegionModel.Compile(region, default));

        foreach (var backend in RegionBackends.ForTests().Where(b => b.Target.Processor != Processor.Npu))
        {
            long size = region.TensorBytes + (backend.Target.Processor == Processor.Gpu ? directMl : original).Length;
            using var small = new OrtRegionSession(backend, 1, size - 1);
            Assert.False(small.CanRetain(region, default));
            using var cache = new OrtRegionSession(backend, 1, size);
            Assert.True(cache.CanRetain(region, default));
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var program = cache.Compile(region, default);
                byte[] result = Assert.Single(program.Run(data, default));
                Assert.Equal(backend.Target, program.ObservedTarget);
                Assert.True(PlacementWitness.Agrees(shape, expected, result), $"Unexpected {kind} result on {backend.Target}");
                Assert.Equal(0f, MemoryMarshal.Cast<byte, float>(result)[8192]);
            }
            Assert.Equal(1, cache.CacheHits);
        }
    }
}
