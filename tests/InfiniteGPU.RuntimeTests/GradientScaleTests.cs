using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class GradientScaleTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void GradientsAreCheckedBeforeScalingAndGrowthRejectsOverflow()
    {
        var cases = ProbeKind.All().Where(p => p.ScaleStage.HasValue).ToArray();
        Assert.Equal(4, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var sample = new CalibrationProbe(key, 17);
            var (input, expected) = sample.Data(17);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            Assert.Equal(expected, Assert.Single(Cpu.Execute(region, input, default, default).Tensors));
        }
        TensorSpec scalar = new(ScalarType.Float32, [1]);
        var scale = new GradientScale(GradientScaleStage.Adjust, 2, .5f, 4);
        var count = new GradientScale(GradientScaleStage.Counter, 2, .5f, 4);
        var program = new Region([scalar,new(ScalarType.Int32,[1]),scalar],
            [new(scale,[0,1,2]),new(count,[0,1,2])], [3,4], 2048);
        var result = Cpu.Execute(program, [BitConverter.GetBytes(float.MaxValue),
            BitConverter.GetBytes(3), BitConverter.GetBytes(0f)], default, default).Tensors;
        Assert.Equal(float.MaxValue, BitConverter.ToSingle(result[0]));
        Assert.Equal(0, BitConverter.ToInt32(result[1]));
    }

    [Fact]
    public void ScaleUpdatesRequireTypedStateBeforeLowering()
    {
        TensorSpec x = new(ScalarType.Float32, [7]);
        TensorSpec scalar = new(ScalarType.Float32, []);
        Assert.Throws<InvalidDataException>(() => new GradientScale(GradientScaleStage.Counter, 2, .5f, 0));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new GradientScale(GradientScaleStage.Unscale), [x,x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new GradientScale(GradientScaleStage.Adjust, 2, .5f, 4), [scalar,scalar,scalar]));
    }
}
