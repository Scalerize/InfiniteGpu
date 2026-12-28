using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class MaskedCoordinateTests
{
    [Fact]
    public void WhereAndGatherShareAProvenBoundedSelection()
    {
        var plan = Graph();
        var binding = FxBinding.ForExecution(plan, Data(), 1024, false, default);
        var steps = binding.Program.Steps;
        Assert.Equal(3, steps.Length);
        Assert.Equal(OperationKind.GatherND, steps[0].Operation.Kind);
        Assert.Equal("_unsafe_masked_index", steps[0].Contract?.Schema?.Name);
        Assert.Equal(OperationKind.Where, steps[1].Operation.Kind);
        Assert.Equal(binding.Program.InputCount + 1, steps[2].Inputs.Single());
        Assert.Equal(binding.Program.InputCount + 2, binding.Outputs.Single());
        Assert.ThrowsAny<OperationCanceledException>(() =>
            FxBinding.ForExecution(plan, Data(), 1024, false, new(true)));
    }

    [Fact]
    public void AFalseMaskCannotAuthorizeAnInvalidExternalIndex()
    {
        var inputs = Data();
        inputs[2] = new(FxElementType.Int64, [2], [.. BitConverter.GetBytes(0L), .. BitConverter.GetBytes(5L)]);
        Assert.Throws<InvalidDataException>(() => FxBinding.ForExecution(Graph(), inputs, 1024, false, default));
    }

    [Fact]
    public void MasksMayBroadcastButNotEnlargeAnIndexedResult()
    {
        var inputs = Data();
        inputs[1] = new(FxElementType.Bool, [1], [1]);
        _ = FxBinding.ForExecution(Graph(), inputs, 1024, false, default);
        inputs[1] = new(FxElementType.Bool, [2, 1], [1, 0]);
        Assert.Throws<InvalidDataException>(() => FxBinding.ForExecution(Graph(), inputs, 1024, false, default));
    }

    [Fact]
    public void AZeroTensorMustBeMaterializedBeforeObservation()
    {
        var zero = new FxStep(FxOp.Aten, -1,
            Call: new("_efficientzerotensor", "", [], new(new AtenIntegers("size", [2]))));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 0, [zero], [0]), [], 1024, false, default));
    }

    [Fact]
    public void TheResizedPrivateOutputCannotEscapeOrChangeType()
    {
        FxBinding Bind(int length = 2, ScalarType type = ScalarType.Int64, bool original = false, bool dense = true)
        {
            FxStep[] graph =
            [
                new(FxOp.Aten, 0, Call: new("new_zeros", "", [0],
                    new(new AtenIntegers("size", [length, 1]), new AtenType("dtype", type)))),
                new(FxOp.Aten, 0, Call: new("nonzero", "out", [0, 1], new())),
                new(FxOp.Aten, 2, Call: new("clone", "", [2], dense
                    ? new(new AtenText("memory_format", "contiguous_format")) : new()))
            ];
            return FxBinding.ForExecution(new(0, 1, graph, original ? [1, 3] : [3]), [Data()[0]], 1024, false, default);
        }

        var binding = Bind();
        Assert.True(binding.Program.HasVariableOutputs);
        Assert.Equal("out", Assert.Single(binding.Program.Steps).Contract?.Schema?.Overload);
        Assert.Throws<NotSupportedException>(() => Bind(original: true));
        Assert.Throws<NotSupportedException>(() => Bind(dense: false));
        Assert.Throws<NotSupportedException>(() => Bind(length: 1));
        Assert.Throws<NotSupportedException>(() => Bind(type: ScalarType.Int32));
    }

    [Fact]
    public void StorageAssignmentRequiresANewCloneOfTheWholeDenseSource()
    {
        FxBinding Bind(int offset = 0, int stride = 1, int size = 2, int source = 2, bool expose = false)
        {
            FxStep[] graph =
            [
                new(FxOp.Aten, 1, Call: new("clone", "", [1], new())),
                new(FxOp.Aten, 0, Call: new("clone", "", [0], new())),
                new(FxOp.Aten, 3, Call: new("set_", "source_Tensor_storage_offset", [3, source],
                    new(new AtenInteger("storage_offset", offset), new AtenIntegers("size", [size]),
                        new AtenIntegers("stride", [stride])))),
                new(FxOp.Aten, 4, Call: new("clone", "", [4], new()))
            ];
            return FxBinding.ForExecution(new(0, 2, graph, expose ? [2, 5] : [5]),
                [Data()[0], Data()[0]], 1024, false, default);
        }

        Assert.Equal(2, Bind().Program.Steps.Length);
        Assert.Throws<NotSupportedException>(() => Bind(offset: 1));
        Assert.Throws<NotSupportedException>(() => Bind(stride: 2));
        Assert.Throws<NotSupportedException>(() => Bind(size: 1));
        Assert.Throws<NotSupportedException>(() => Bind(source: 1));
        Assert.Throws<NotSupportedException>(() => Bind(expose: true));
    }

    private static FxTensor[] Data() =>
    [
        new(FxElementType.Float32, [2], new byte[8]),
        new(FxElementType.Bool, [2], [1, 0]),
        new(FxElementType.Int64, [2], [.. BitConverter.GetBytes(0L), .. BitConverter.GetBytes(-1L)])
    ];

    private static FxRegion Graph() => new(0, 3,
        [new(FxOp.Aten, 0, Call: new("_unsafe_masked_index", "", [0, 1, 2],
            new(new AtenInteger("fill", -5)))), new(FxOp.Aten, 3, Call: new("clone", "", [3], new()))], [4]);
}
