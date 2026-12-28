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

public sealed class GridAdjointTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static TensorSpec F(params long[] dims) => new(ScalarType.Float32, dims);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void GradientsRunThroughOrdinaryOnnxOperationsAcrossEveryNewCalibrationProfile()
    {
        var probes = ProbeKind.All().Where(p => p.Operation is OperationKind.AffineGridGradient or
            OperationKind.GridSampleGradient).ToArray();
        Assert.Equal(36, probes.Distinct().Count());
        foreach (var key in probes)
        {
            var sample = new CalibrationProbe(key, 5);
            var (input, expected) = sample.Data(3);
            var program = sample.Program;
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).Graph;
            Assert.All(graph.Node, node => Assert.True(string.IsNullOrEmpty(node.Domain)));
            var actual = Assert.Single(Cpu.Execute(program, input, default, default).Tensors);
            var found = MemoryMarshal.Cast<byte,float>(actual);
            var reference = MemoryMarshal.Cast<byte,float>(expected);
            Assert.Equal(reference.Length, found.Length);
            for (int i = 0; i < found.Length; ++i) Assert.InRange(Math.Abs(found[i] - reference[i]), 0, 1e-5f);
        }
    }

    [Theory]
    [InlineData(GridPadding.Zeros, false)]
    [InlineData(GridPadding.Zeros, true)]
    [InlineData(GridPadding.Border, false)]
    [InlineData(GridPadding.Border, true)]
    public void RepeatedCoordinatesScatterIntoDistinctBatchesAndMatchFiniteDifferences(GridPadding padding, bool align)
    {
        var image = F(2,2,2,3);
        var grid = F(2,1,2,2);
        var seed = F(2,2,1,2);
        var op = new GridSampling(4, GridInterpolation.Linear, padding, align);
        Region Build(long budget) => new([seed,image,grid],
            [new(new GridAdjoint(op,false),[0,1,2]),new(new GridAdjoint(op,true),[0,1,2])], [3,4], budget);
        var region = Build(1 << 20);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        float[] x = [.. Enumerable.Range(0,24).Select(i => (i % 7 - 3) * .5f)];
        float[] dy = [1,-.25f,3,1,.5f,-2,.25f,1];
        float[] g = [-.25f,.125f,-.25f,.125f,.875f,-.375f,.875f,-.375f];
        var values = Cpu.Execute(region, [Raw(dy),Raw(x),Raw(g)], default, default).Tensors;
        var forward = new Region([image,grid], [new(op,[0,1])], [2], 4096);
        double Loss()
        {
            var y = MemoryMarshal.Cast<byte,float>(Assert.Single(Cpu.Execute(forward,
                [Raw(x),Raw(g)], default, default).Tensors));
            double sum = 0;
            for (int i = 0; i < y.Length; ++i) sum += y[i] * dy[i];
            return sum;
        }
        for (int slot = 0; slot < 2; ++slot)
        {
            float[] data = slot == 0 ? x : g;
            var actual = MemoryMarshal.Cast<byte,float>(values[slot]);
            const float h = 1f / 1024;
            for (int i = 0; i < data.Length; ++i)
            {
                data[i] += h;
                double up = Loss();
                data[i] -= 2*h;
                double down = Loss();
                data[i] += h;
                Assert.InRange(Math.Abs(actual[i] - (up-down)/(2*h)), 0, .001);
            }
        }
        g[0] = float.NaN;
        Assert.Throws<NotSupportedException>(() => region.ValidateIndexedInputs([Raw(dy), Raw(x), Raw(g)], default));
    }

    [Fact]
    public void RejectsMismatchedSeedMasksModesAndLayouts()
    {
        var sampler = new GridSampling(4, GridInterpolation.Linear, GridPadding.Zeros, false);
        var op = new GridAdjoint(sampler, true);
        Assert.Throws<NotSupportedException>(() => new GridAdjoint(new GridSampling(4,
            GridInterpolation.Cubic,GridPadding.Zeros,false),false));
        Assert.Throws<NotSupportedException>(() => new GridAdjoint(new GridSampling(4,
            GridInterpolation.Linear,GridPadding.Reflection,false),false));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [F(1,1,2,2),F(1,1,3,4),F(1,2,3,2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new GridAdjoint(new AffineGrid([1,1,2,3],false)), [F(1,2,3,3)]));
        var schema = AtenOperations.Resolve("grid_sampler_2d_backward","")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema,
            [F(1,1,2,2),F(1,1,3,4),F(1,2,2,2)], new(new AtenInteger("interpolation_mode",0),
            new AtenInteger("padding_mode",0), new AtenFlag("align_corners",false), new AtenIntegers("output_mask", [1,0]))));
    }
}
