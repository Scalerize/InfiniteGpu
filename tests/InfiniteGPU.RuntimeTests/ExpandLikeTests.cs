using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ExpandLikeTests(ITestOutputHelper log)
{
    [Fact]
    public void FillReadsOnlyTheTargetShapeAndPreservesSignedZeros()
    {
        var op = new TensorOperation(OperationKind.ExpandLike);
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 3]), new(ScalarType.Float32, [3]),
            new(ScalarType.Float32, [])];
        var region = new Region(inputs, [new(op, [0, 1]), new(op, [0, 2])], [3, 4], 256);
        static byte[] Bytes(params ReadOnlySpan<float> values) => MemoryMarshal.AsBytes(values).ToArray();
        var ignored = Bytes(float.NaN, float.PositiveInfinity, float.NegativeInfinity, 8, 1, -3);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
            [ignored, Bytes(-0f, .5f, -2f), Bytes(0f)], default, default);
        Assert.Equal(Bytes(-0f, .5f, -2f, -0f, .5f, -2f), result.Tensors[0]);
        Assert.Equal(new byte[24], result.Tensors[1]);
        Assert.True(float.IsNaN(BitConverter.ToSingle(ignored)));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(op, [inputs[0], new(ScalarType.Float32, [3, 1])]));

        StrictGpuOracle.VerifyIfRequested(log, region, [ignored, Bytes(-0f, .5f, -2f), Bytes(0f)], result.Tensors);
    }

    [Fact]
    public void RestrictFillValueShapeAndAllocatorOptionsAndCopySynchronization()
    {
        TensorSpec matrix = new(ScalarType.Float32, [2, 3]);
        var row = new TensorSpec(ScalarType.Float32, [3]);
        var copy = AtenOperations.Resolve("copy", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(copy, [matrix, row],
            new(new AtenFlag("non_blocking", true))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("fill", "Tensor")!,
            [matrix, row], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("zeros_like", "")!,
            [matrix], new(new AtenFlag("pin_memory", true))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(AtenOperations.Resolve("ones_like", "")!,
            [matrix], new(new AtenType("dtype", ScalarType.Int64))));
    }
}
