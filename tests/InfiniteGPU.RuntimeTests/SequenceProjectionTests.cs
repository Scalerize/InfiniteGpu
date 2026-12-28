using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SequenceProjectionTests
{
    private static TensorSpec F(params long[] dims) => new(ScalarType.Float32, dims);

    [Fact]
    public void FlatInputCompletelyCoversTheIndividualPrivateTemplates()
    {
        var schema = AtenOperations.Resolve("unflatten_dense_tensors", "")!;
        TensorSpec[] values = [F(8), F(), F(3), F(2,2)];
        Assert.Equal(3, AtenOperations.ViewCount(schema, 4));
        for (int i = 0; i < 3; ++i)
        {
            var projection = AtenOperations.BindCall(schema, values, new(), true, i, 3);
            var section = Assert.IsType<FlatSection>(projection.Operation);
            Assert.Equal(new long[] { 0,1,4 }[i], section.Offset);
            Assert.Equal(new long[] { 1,4,8 }[i], section.End);
            Assert.True(values[i + 1].Matches(projection.Result));
            Assert.Equal(new[] {0}, projection.Operands);
        }
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, values, new(), false, 1, 3));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, values, new(), true, 0, 4));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [F(7), F(), F(3), F(2,2)], new(), true, 0, 3));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [F(9), F(), F(3), F(2,2)], new(), true, 0, 3));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [F(2,4), F(8)], new(), true, 0, 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new FlatSection(1, [4,2]), [F(8)]));
    }

    [Fact]
    public void InvalidOrOversizedCombinationsFailBeforeBuildingIndexData()
    {
        var operation = new CombinationRows(3, false);
        Assert.Equal(10, operation.Count(5));
        Assert.Equal(35, new CombinationRows(3, true).Count(5));
        Assert.Throws<NotSupportedException>(() => operation.Count(2));
        Assert.Throws<NotSupportedException>(() => operation.Count(int.MaxValue));
        Assert.Throws<NotSupportedException>(() => new CombinationRows(1, true).Count(65537));
        Assert.Throws<NotSupportedException>(() => new CombinationRows(0, true));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [F(2,3)]));
        Region Program(long budget) => new([F(5)], [new(operation, [0])], [1], budget);
        var region = Program(4096);
        Assert.Equal(5L * 4 + 30L * 12, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Program(region.TensorBytes - 1));
    }

    [Fact]
    public void ShapeTensorIsCheckedOnEachBindingBeforeExecution()
    {
        var graph = new FxRegion(0, 2, [new(FxOp.Aten, 0, Call: new("_reshape_from_tensor", "", [0,1], new())),
            new(FxOp.Aten, 2, Call: new("clone", "", [2], new()))], [3]);
        var matrix = new FxTensor(FxElementType.Float32, [2,3], new byte[24]);
        FxBinding Bind(long[] axes, bool training = false) => FxBinding.ForExecution(graph, [matrix,
            new(FxElementType.Int64, [axes.Length], MemoryMarshal.AsBytes(axes.AsSpan()).ToArray())], 1024, training, default);
        Assert.Equal(new long[] {3,2}, Bind([3,-1]).Program.Values[^1].Dimensions.ToArray());
        Assert.Equal(new long[] {6}, Bind([6]).Program.Values[^1].Dimensions.ToArray());
        Assert.Throws<InvalidDataException>(() => Bind([8]));
        Assert.Throws<NotSupportedException>(() => Bind([0,2]));
        Assert.Throws<NotSupportedException>(() => Bind([3,2], true));
        Assert.Throws<NotSupportedException>(() => Bind([1,1,1,1,1,1,1,1,6]));
    }

    [Fact]
    public void SectionAndCombinationCalibrationsAreDistinctAndUseTheUsualCpuBackend()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var selected = ProbeKind.All().Where(p => p.SequenceProjection).ToArray();
        Assert.Equal(2, selected.Length);
        foreach (var kind in selected)
        foreach (int side in new[] {8,128})
        {
            var probe = new CalibrationProbe(kind, side);
            Assert.Equal(kind, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (input, expected) = probe.Data(37);
            var result = runtime.Execute(probe.Program, input, new(Processor.Cpu, false), default);
            Assert.Equal(expected, result.Tensors[0]);
        }
    }
}
