using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class DenseAllocationTests
{
    private static readonly FxTensor Input = new(FxElementType.Float32, [2,3], new byte[24]);
    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
    private static FxStep Write(int slot) => new(FxOp.Aten, 0, Call: new("clone", "out", [0, slot], new()));
    private static FxBinding Bind(FxRegion source, bool training = false) =>
        FxBinding.ForExecution(source, [Input], 1024, training, default);

    [Fact]
    public void EmptyCanOnlyDisappearIntoAnExclusiveFullWrite()
    {
        var create = new FxStep(FxOp.Aten, -1,
            Call: new("empty", "memory_format", [], new(new AtenIntegers("size", [2, 3]))));
        FxRegion source = new(0, 1, [create, Write(1), Clone(2)], [3]);
        Assert.Equal(2, Bind(source).Program.Steps.Length);
        Assert.Throws<NotSupportedException>(() => Bind(source, true));
        Assert.Throws<NotSupportedException>(() => Bind(source with { Outputs = [1, 3] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with { Outputs = [2, 3] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with { Steps = [create], Outputs = [1] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with
            { Steps = [create, Clone(1), Write(1), Clone(3)], Outputs = [4] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with
            { Steps = [create, Write(1), Clone(2), Clone(1)], Outputs = [3, 4] }));
    }

    [Fact]
    public void StorageMayNotBeBorrowedPermutedOverlappedOrResized()
    {
        FxRegion Make(string name, int slot, params AtenArgument[] args) => new(0, 1,
            [Clone(0), new(FxOp.Aten, slot, Call: new(name, "out", [slot], new(args))), Write(2), Clone(3)], [4]);
        var size = new AtenIntegers("size", [2,3]);
        Assert.Equal(2, Bind(Make("empty", 1, size)).Program.Steps.Length);
        Assert.Throws<NotSupportedException>(() => Bind(Make("empty", 0, size)));
        Assert.Throws<NotSupportedException>(() => Bind(Make("empty", 1, new AtenIntegers("size", [3,2]))));
        Assert.Throws<NotSupportedException>(() => Bind(Make("empty", 1, size) with { Outputs = [1,4] }));
        Assert.Throws<NotSupportedException>(() => Bind(Make("empty_strided", 1, size, new AtenIntegers("stride", [0,1]))));
        Assert.Throws<NotSupportedException>(() => Bind(Make("empty_permuted", 1, size,
            new AtenIntegers("physical_layout", [1,0]))));
        Assert.Null(AtenOperations.FunctionalEquivalent(AtenOperations.Resolve("empty", "out")! with { Mutable = false }));
    }
}
