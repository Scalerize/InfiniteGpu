using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class ShapeWriteTests
{
    private static readonly FxTensor Input = new(FxElementType.Float32, [2,3], new byte[24]);
    private static FxStep Clone(int slot, bool dense = false) => new(FxOp.Aten, slot, Call:
        new("clone", "", [slot], dense ? new(new AtenText("memory_format", "contiguous_format")) : new()));
    private static FxStep Transpose(int slot) => new(FxOp.Aten, slot, Call:
        new("transpose_", "", [slot], new(new AtenInteger("dim0", 0), new AtenInteger("dim1", 1))));
    private static FxBinding Bind(FxRegion plan, bool training = false) =>
        FxBinding.ForExecution(plan, [Input], 1024, training, default);

    [Fact]
    public void NoGradRenormStillMutatesAndRequiresAnUnobservableCopy()
    {
        static FxStep Scale(int weight) => new(FxOp.Aten,weight,Call:
            new("_no_grad_embedding_renorm_","",[weight,1],new(new AtenNumber("max_norm",2.5),new AtenNumber("norm_type",2))));
        var index = new FxTensor(FxElementType.Int64,[1],BitConverter.GetBytes(0L));
        FxBinding Prove(FxRegion graph,bool training = false) =>
            FxBinding.ForExecution(graph,[Input,index],2048,training,default);
        FxRegion source = new(0,2,[Clone(0),Scale(2),Clone(3)],[4]);
        var plan = Prove(source);
        Assert.IsType<EmbeddingRenorm>(plan.Program.Steps[0].Operation);
        Assert.Throws<NotSupportedException>(() => Prove(source,true));
        Assert.Throws<NotSupportedException>(() => Prove(source with { Outputs = [2,4] }));
        Assert.Throws<NotSupportedException>(() => Prove(new(0,2,[Scale(0),Clone(2)],[3])));
    }

    [Fact]
    public void FunctionalResizeCannotCreateUninitializedStorage()
    {
        static FxRegion Resize(long[] shape) => new(0, 1, [new(FxOp.Aten, 0,
            Call: new("resize", "", [0], new(new AtenIntegers("size",shape))))], [1]);
        var binding = Bind(Resize([3,2]));
        Assert.Equal(new long[] {3,2}, binding.Program.Values[^1].Dimensions.ToArray());
        Assert.Throws<InvalidDataException>(() => Bind(Resize([7])));
        Assert.Throws<InvalidDataException>(() => Bind(Resize([2])));
        Assert.Throws<NotSupportedException>(() => Bind(Resize([-1])));
        var wrong = Input with { Shape = [2,2], Data = new byte[16] };
        FxRegion template = new(0, 2, [new(FxOp.Aten, 0,
            Call: new("resize_as", "", [0,1], new()))], [2]);
        Assert.Throws<InvalidDataException>(() => FxBinding.ForExecution(template, [Input, wrong], 1024, false, default));
    }

    [Fact]
    public void MetadataCannotMutateAnArgumentOrEscapeItsExclusiveDenseCopy()
    {
        FxRegion source = new(0, 1, [Clone(0), Transpose(1), Clone(2, true)], [3]);
        var binding = Bind(source);
        var first = binding.Program.Steps[0];
        Assert.Equal(2, binding.Program.Steps.Length);
        Assert.Equal(OperationKind.Transpose, first.Operation.Kind);
        Assert.Same(AtenOperations.Resolve("transpose_", ""), first.Contract?.Schema);
        Assert.Equal(1, first.SourceIndex);
        Assert.Equal(new long[] {3, 2}, binding.Program.Values[^1].Dimensions.ToArray());
        Assert.Throws<NotSupportedException>(() => Bind(source, true));
        Assert.Throws<NotSupportedException>(() => Bind(source with { Outputs = [1, 3] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with { Outputs = [2, 3] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with { Steps = [Clone(0), Transpose(1), Clone(2)] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with
            { Steps = [Transpose(0), Clone(1, true)], Outputs = [2] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with
            { Steps = [Clone(0), Transpose(1), Clone(2, true), Clone(1)], Outputs = [3, 4] }));
        Assert.Throws<NotSupportedException>(() => Bind(source with
            { Steps = [Clone(0), Transpose(1), Clone(2, true), Clone(2)], Outputs = [3, 4] }));
    }

    [Fact]
    public void ShapeOnlyResizesCannotTruncateExtendOrInferStorage()
    {
        FxRegion Resize(long[] shape) => new(0, 1, [Clone(0),
            new(FxOp.Aten, 1, Call: new("resize_", "", [1], new(new AtenIntegers("size", shape)))), Clone(2)], [3]);
        Assert.Equal(new long[] { 1, 3, 2 }, Bind(Resize([1, 3, 2])).Program.Values[^1].Dimensions.ToArray());
        Assert.Throws<InvalidDataException>(() => Bind(Resize([3,3])));
        Assert.Throws<InvalidDataException>(() => Bind(Resize([1,2])));
        Assert.Throws<NotSupportedException>(() => Bind(Resize([-1,2])));
        Assert.Throws<NotSupportedException>(() => Bind(Resize([0])));
        Assert.Throws<NotSupportedException>(() => Bind(new(0, 1, [Clone(0),
            new(FxOp.Aten, 1, Call: new("as_strided_", "", [1],
                new(new AtenIntegers("size", [2, 3]), new AtenIntegers("stride", [1, 1])))), Clone(2)], [3])));
        var actual = AtenOperations.Resolve("resize_", "")!;
        Assert.Null(AtenOperations.FunctionalEquivalent(actual with { Mutable = false }));
        Assert.Null(AtenOperations.FunctionalEquivalent(actual with { Name = "resize_as_" }));
    }
}
