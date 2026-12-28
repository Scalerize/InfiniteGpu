using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SequenceReversalTests
{
    [Theory]
    [InlineData(true, ScalarType.Float32)]
    [InlineData(false, ScalarType.Float32)]
    [InlineData(true, ScalarType.Int64)]
    [InlineData(false, ScalarType.Int64)]
    public void ReversesOnlyTheValidPrefixAndValidatesEachBatch(bool batchFirst, ScalarType type)
    {
        var kind = new ProbeKind(OperationKind.ReverseSequence, type) { BatchFirst = batchFirst };
        var probe = new CalibrationProbe(kind, 7);
        var region = probe.Program;
        Assert.Equal(kind, ProbeKind.Of(region, region.Steps[0]));
        var (data, expected) = probe.Data(33);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(expected, Assert.Single(runtime.Execute(region, data, default, default).Tensors));
        var indexed = RegionModel.Build(region, default, directMl: true);
        Assert.Equal("Gather", indexed.Graph.Node[^1].OpType);
        Assert.DoesNotContain(indexed.Graph.Node, n => n.OpType == "ReverseSequence");
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        Assert.Equal(expected, OnnxRevisionTests.RunOriginal(indexed, region, data, options));
        var tight = new Runtime.TensorRegion([region.Values[0], region.Values[1]], region.Steps.ToArray(),
            [2], region.TensorBytes);
        Assert.True(RecurrentPlan.CanExpand(tight, directMl: false));
        Assert.False(RecurrentPlan.CanExpand(tight, directMl: true));
        Assert.Throws<NotSupportedException>(() => RegionModel.Build(tight, default, directMl: true));
        foreach (long value in new long[] { -1, 8, 1L << 32, long.MaxValue })
        {
            MemoryMarshal.Cast<byte, long>(data[1])[1] = value;
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(data, default));
        }
        data[1] = [1, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(data, default));
    }

    [Fact]
    public void AxesMustBeDistinctAndLengthsMustUseOneInt64PerSequence()
    {
        var node = new NodeProto { OpType = "ReverseSequence", Input = { "data", "lengths" }, Output = { "out" } };
        var op = Assert.IsType<SequenceReversal>(OnnxOperations.Normalize(node, 10, 2));
        Assert.False(op.BatchFirst);
        Assert.Null(OnnxOperations.Normalize(node, 10, 1));
        node.Attribute.Add(new AttributeProto { Name = "time_axis", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        Assert.Null(OnnxOperations.Normalize(node, 10, 2));
        node.Attribute[0].I = -1;
        Assert.Null(OnnxOperations.Normalize(node, 10, 2));
        var input = new TensorSpec(ScalarType.Float32, [4, 3]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [input, new(ScalarType.Int32, [3])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [input, new(ScalarType.Int64, [4])]));
    }
}
