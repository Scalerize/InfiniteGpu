using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RecurrentCellTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void IndependentGateAndGradientReferencesCoverOddWidthsAndEverySavedPort()
    {
        var cases = ProbeKind.All().Where(p => p.CellProjection != null).ToArray();
        Assert.Equal(28, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var sample = new CalibrationProbe(key, 7);
            var (input, expected) = sample.Data(17);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            var tensor = Assert.Single(Cpu.Execute(region, input, default, default).Tensors);
            var result = MemoryMarshal.Cast<byte, float>(tensor);
            var reference = MemoryMarshal.Cast<byte, float>(expected);
            Assert.Equal(reference.Length, result.Length);
            for (int i = 0; i < result.Length; ++i)
                Assert.InRange(Math.Abs(reference[i] - result[i]), 0, 3e-6f);
        }
    }

    [Theory]
    [InlineData(CellVariant.GruDifferentiable, 2)]
    [InlineData(CellVariant.LstmDifferentiable, 3)]
    public void NonconsecutivePortsReuseNonlinearitiesAndChargeWorkspaceOnce(CellVariant variant, int gates)
    {
        var first = new RecurrentCellStep(variant, 0);
        var last = new RecurrentCellStep(variant, 4);
        var specs = RecurrentCellLayout.Operands(first, 3, 5);
        var layout = new RecurrentCellLayout(first, specs);
        int n = specs.Length;
        System.Collections.Immutable.ImmutableArray<int> slots = [.. Enumerable.Range(0, n)];
        var paired = new Region(specs, [new(first, slots), new(last, slots)], [n,n+1], 1 << 20);
        Assert.True(paired.SharesCellStep(1));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(paired, default)).Graph;
        Assert.Equal(gates, graph.Node.Count(node => node.OpType == "Sigmoid"));
        var single = new Region(specs, [new(first, slots)], [n], 1 << 20);
        Assert.Equal(single.TensorBytes + paired.Values[n+1].Bytes, paired.TensorBytes);
        Assert.True(single.TensorBytes > layout.Workspace);
        Assert.Throws<InvalidDataException>(() =>
            new Region(specs, [new(first, slots), new(last, slots)], [n,n+1], paired.TensorBytes - 1));
    }

    [Fact]
    public void IncompleteGatesUnboundAliasesAndDisabledBiasFailBeforeExecution()
    {
        var op = new RecurrentCellStep(CellVariant.GruGradient, 0);
        var operands = RecurrentCellLayout.Operands(op, 3, 2);
        var gru = AtenOperations.Resolve("_thnn_fused_gru_cell_backward", "")!;
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(gru, operands, new(new AtenFlag("has_bias", false))));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(op, [operands[0], new(ScalarType.Float32, [3,8])]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(op, [operands[0], new(ScalarType.Int64, [3,10])]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecurrentCellStep(CellVariant.LstmGradientImpl, 3));
        var lstm = AtenOperations.Resolve("_thnn_differentiable_lstm_cell_backward", "")!;
        var dense = RecurrentCellLayout.Operands(new(CellVariant.LstmDifferentiable, 0), 2, 3);
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(lstm, dense, new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(lstm, dense[..^1], new(), internalView: true));
    }
}
