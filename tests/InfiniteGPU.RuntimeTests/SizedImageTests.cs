using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SizedImageTests
{
    private static readonly TensorSpec Image = new(ScalarType.Float32, [1,2,2,2]);

    [Fact]
    public void OriginalSizeAndAlignmentSemanticsAreExplicit()
    {
        var bilinear = AtenOperations.Resolve("__upsample_bilinear", "size_list")!;
        var fixedSize = new AtenArguments(new AtenIntegers("size", [3,3]));
        var op = AtenOperations.BindCall(bilinear, [Image], fixedSize).Operation;
        Assert.Equal(new LinearResize(4, [3,3], true, true, [2,3]).Sampling, Assert.IsType<LinearResize>(op).Sampling);
        var interpolate = AtenOperations.Resolve("__interpolate", "")!;
        var size = new AtenInteger("size", 4);
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(interpolate, [Image], new(size, new AtenFlag("antialias", true))));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(interpolate, [Image], new(size, new AtenNumber("scale_factor", 1.5))));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(interpolate, [Image], new(size, new AtenFlag("align_corners", true))));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(interpolate, [Image], new(size, new AtenText("mode", "bicubic"))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(interpolate, [Image], fixedSize));
    }
}
