using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class GatherGradientTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RepeatedTokensContributeOnlyToTheirRow(bool padded, bool scaled)
    {
        var op = GatherAdjoint.Table(4, 2, padded ? 1 : -1, scaled);
        var gradient = new TensorSpec(ScalarType.Float32, [2, 2, 2]);
        var indices = new TensorSpec(ScalarType.Int64, [2, 2]);
        var shape = new GatherGradientLayout(op, [gradient, indices]);
        Assert.Equal(new long[] { 4, 2 }, shape.Output.Dimensions);
        // Zeros, shape, coordinate tuples, optional histogram and mask.
        long workspace = 32 + 16 + 8 + 32 + (scaled ? 8 * 3 + 4 * (8 + 16 + 8 + 1) : 0)
            + (padded ? 8 + 4 + 8 + 32 : 0);
        long budget = 32 + 32 + 32 + workspace;
        Region Build(long limit) => new([gradient, indices], [new(op, [0, 1])], [2], limit);
        var program = Build(budget);
        Assert.Equal(budget, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(budget - 1));
        Assert.Equal(20 + (scaled ? 28 : 0) + (padded ? 12 : 0), RegionWork.Estimate(program));
        byte[][] data = [Bytes([1, 2, padded ? float.NaN : 3, 4, 5, 6, 7, 8]), Ids([2, 1, 2, 3])];
        byte[] answer = Bytes([0, 0, padded ? 0 : 3, padded ? 0 : 4, scaled ? 3 : 6, scaled ? 4 : 8, 7, 8]);
        Verify(program, data, answer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SelectionExpandsEachAxisOrUsesPerElementIndices(bool select)
    {
        var g = new TensorSpec(ScalarType.Float32, [2, 3]);
        var x = new TensorSpec(ScalarType.Float32, [2, 4]);
        var index = new TensorSpec(ScalarType.Int64, select ? [3] : [2, 3]);
        TensorSpec[] inputs = select ? [g, index] : [g, x, index];
        var op = select ? GatherAdjoint.Select(-1, [2, 4]) : GatherAdjoint.Elements(-1);
        long bytes = inputs.Sum(spec => spec.Bytes) + 32 + 32 + 16 + (select ? 32 + 24 + 48 : 0);
        Region Build(long limit) => new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], limit);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal(select ? 23 : 20, RegionWork.Estimate(region));
        byte[] values = Bytes([1, 2, 3, 4, 5, 6]);
        byte[][] data = select ? [values, Ids([2, 0, 2])] :
            [values, Bytes([.. Enumerable.Repeat(float.NaN, 8)]), Ids([2, 0, 2, 3, 3, 1])];
        Verify(region, data, select ? Bytes([2, 0, 4, 0, 5, 0, 10, 0]) : Bytes([2, 0, 4, 0, 0, 6, 0, 9]));
    }

    [Fact]
    public void GatherCanCoverOnlyAPrefixOfAnotherDimension()
    {
        var op = GatherAdjoint.Elements(0);
        var g = new TensorSpec(ScalarType.Float32, [3, 1]);
        var x = new TensorSpec(ScalarType.Float32, [2, 3]);
        var ids = new TensorSpec(ScalarType.Int64, [3, 1]);
        var region = new Region([g, x, ids], [new(op, [0, 1, 2])], [3], 512);
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = cpu.Execute(region, [Bytes([1, 2, 3]), new byte[x.Bytes], Ids([1, 0, 1])], default, default);
        Assert.Equal(Bytes([2, 0, 0, 4, 0, 0]), Assert.Single(result.Tensors));
    }

    [Fact]
    public void RejectsUncheckedIndicesInvalidAxesAndUnsupportedProfiles()
    {
        var gradient = new TensorSpec(ScalarType.Float32, [2, 3]);
        var indices = new TensorSpec(ScalarType.Int64, [2]);
        var op = GatherAdjoint.Table(2, 3);
        var program = new Region([gradient, indices], [new(op, [0, 1])], [2], 1024);
        foreach (var value in new[] { -1L, 2, long.MinValue, long.MaxValue })
            Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs([new byte[24], Ids([0, value])], default));
        Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs([new byte[24], Ids([1])], default));
        Assert.Throws<OperationCanceledException>(() => program.ValidateIndexedInputs(
            [new byte[24], Ids([0, 1])], new CancellationToken(true)));
        Assert.Throws<NotSupportedException>(() => new Region([gradient, indices],
            [new(new TensorOperation(OperationKind.Identity), [1]), new(op, [0, 2])], [3], 1024));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [gradient, new(ScalarType.Int64, [3])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [gradient, new(ScalarType.Float32, [2])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(GatherAdjoint.Select(-3, [2, 3]), [gradient, indices]));
        Assert.Throws<InvalidDataException>(() => GatherAdjoint.Table(2, 3, -2));
        Assert.Throws<InvalidDataException>(() => GatherAdjoint.Table(2, 3, 2));
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(GatherAdjoint.Table(1, 1, scaleByFrequency: true),
            [new(ScalarType.Float32, [16_777_217, 1]), new(ScalarType.Int64, [16_777_217])]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("embedding_backward", "")!,
            [gradient, indices], new(new AtenInteger("num_weights", 3), new AtenInteger("padding_idx", -1),
                new AtenFlag("scale_grad_by_freq", false), new AtenFlag("sparse", true))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("gather_backward", "")!,
            [gradient, gradient, new(ScalarType.Int64, [2, 3])], new(new AtenInteger("dim", 1),
                new AtenFlag("sparse_grad", true))));
    }

    private void Verify(Region program, byte[][] data, byte[] answer)
    {
        var graph = RegionModel.Compile(program, default);
        PortableRoundTrip.Check(program, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(answer, Assert.Single(cpu.Execute(program, data, default, default).Tensors));
        StrictGpuOracle.VerifyIfRequested(log, program, data, [answer]);
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Ids(long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
