using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SpatialKernelTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void FusedAndDirectionalCombinationsComputeTheThreeDistinctProjections()
    {
        var cases = ProbeKind.All().Where(p => p.Operation == OperationKind.CombinedConvolution).ToArray();
        Assert.Equal(3, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var sample = new CalibrationProbe(key, 7);
            var (input, expected) = sample.Data(17);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            Assert.Equal(expected, Assert.Single(Cpu.Execute(region, input, default, default).Tensors));
        }
    }

    [Fact]
    public void TransposedConvolutionRequiresTheExactSeedShapeAndCounterpart()
    {
        var source = AtenOperations.Resolve("mps_convolution_transpose_backward", "")!;
        TensorSpec x = new(ScalarType.Float32,[1,4,3,3]);
        TensorSpec y = new(ScalarType.Float32,[1,2,6,6]);
        TensorSpec w = new(ScalarType.Float32,[4,1,3,3]);
        var arguments = new AtenArguments(new AtenIntegers("stride",[2,2]),new AtenIntegers("padding",[1,1]),
            new AtenIntegers("output_padding",[1,1]),new AtenIntegers("dilation",[1,1]),
            new AtenInteger("groups",2),new AtenIntegers("output_mask",[1,1]));
        var dx = AtenOperations.BindCall(source,[x,y,w],arguments);
        var dw = AtenOperations.BindCall(source,[x,y,w],arguments,output: 1);
        Assert.True(dx.Result.Matches(x));
        Assert.True(dw.Result.Matches(w));
        // A 5x5 and a 6x6 seed can map to the same 3x3 gradient. Only
        // the size chosen by output_padding may be accepted.
        TensorSpec wrong = new(ScalarType.Float32,[1,2,5,5]);
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(source,[x,wrong,w],arguments));
    }

    [Fact]
    public void FusedConvolutionRejectsResidualBroadcastAndVendorTuningFlags()
    {
        TensorSpec x = new(ScalarType.Float32,[1,4,3,3]);
        TensorSpec y = new(ScalarType.Float32,[1,4,1,1]);
        TensorSpec w = new(ScalarType.Float32,[4,2,1,1]);
        var operation = new ConvolutionCombination(new(2,2,false,[1,1],[0,0],[1,1]),false,.5f);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation,[x,w,y]));
        var source = AtenOperations.Resolve("cudnn_convolution", "")!;
        var arguments = new AtenArguments(new AtenIntegers("stride",[1,1]),new AtenIntegers("padding",[0,0]),
            new AtenIntegers("dilation",[1,1]),new AtenInteger("groups",2),
            new AtenFlag("benchmark",false),new AtenFlag("deterministic",false),new AtenFlag("allow_tf32",true));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(source,[x,w],arguments));
    }
}
