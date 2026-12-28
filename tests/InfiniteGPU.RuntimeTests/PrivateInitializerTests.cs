using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class PrivateInitializerTests
{
    [Theory]
    [InlineData("_no_grad_normal_")]
    [InlineData("_no_grad_uniform_")]
    [InlineData("_no_grad_zero_")]
    [InlineData("_no_grad_fill_")]
    public void OnlyAnUnobservedCloneCanBeInitialized(string name)
    {
        AtenArguments args = name switch
        {
            "_no_grad_normal_" => new(new AtenNumber("mean", .25), new AtenNumber("std", 1)),
            "_no_grad_uniform_" => new(new AtenNumber("a", 0), new AtenNumber("b", 1)),
            "_no_grad_zero_" => new(),
            _ => new(new AtenNumber("val", 2))
        };
        var source = AtenOperations.Resolve(name, "")!;
        bool random = AtenOperations.IsSample(source);
        var values = new FxTensor(FxElementType.Float32, [2, 16], new byte[128]);
        FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        FxStep Initialize(int slot) => new(FxOp.Aten, slot, Call: new(name, "", [slot], args));
        FxTensor[] inputs = random ? [values, new(FxElementType.Int32, [2, 16], new byte[128])] : [values];
        int first = inputs.Length;
        var graph = new FxRegion(0, first, [Clone(0), Initialize(first), Clone(first + 1)], [first + 2]);
        FxBinding Check(FxRegion plan) => FxBinding.ForExecution(plan, inputs, 1024, false, default);
        var result = Check(graph);
        Assert.Contains(result.Program.Steps, step => ReferenceEquals(source, step.Contract?.Schema));
        Assert.Throws<NotSupportedException>(() => Check(graph with
            { Steps = [Initialize(0), Clone(first)], Outputs = [first + 1] }));
        Assert.Throws<NotSupportedException>(() => Check(graph with { Outputs = [first, first + 2] }));
        Assert.Throws<InvalidDataException>(() => AtenOperations.InitializerArguments(source,
            new(new AtenInteger("unknown", 0))));
        if (!random) return;
        Assert.Throws<InvalidDataException>(() => AtenOperations.InitializerArguments(source,
            new(new AtenNumber("std", 1))));
    }
}
