using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SliceOperationTests
{
    private static readonly TensorSpec Input = new(ScalarType.Float32, [2, 3, 4]);
    private static readonly float[] Values = [.. Enumerable.Range(0, 24).Select(i => (float)i)];

    private static TensorProto Parameter(string name, params long[] values) => new()
    {
        Name = name, DataType = 7, Dims = { values.Length }, Int64Data = { values }
    };

    private static SliceOperation? Normalize(string[] names, TensorProto?[] parameters, int opset = 13)
    {
        var node = new NodeProto { OpType = "Slice", Input = { "input", names }, Output = { "output" } };
        return (SliceOperation?)OnnxOperations.Normalize(node, opset, 3, sliceParameters: parameters);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(13)]
    public void FixedOnnxParametersWithNegativeBoundsLowerToTheSameAtenSlice(int opset)
    {
        var name = new[] { "start", "end", "axis", "step" };
        var op = Assert.IsType<SliceOperation>(Normalize(name,
            [Parameter("start", -3), Parameter("end", long.MaxValue),
                Parameter("axis", opset >= 11 ? -1 : 2), Parameter("step", 2)], opset));
        var aten = Bind("slice", "Tensor", new AtenInteger("dim", -1), new AtenInteger("start", -3),
            new AtenNone("end"), new AtenInteger("step", 2));
        Assert.Equal(op.Starts.AsSpan().ToArray(), aten.Starts);
        Assert.Equal(op.Axes.AsSpan().ToArray(), aten.Axes);
        float[] expected = [.. Values.Where((_, i) => i % 2 == 1)];
        AssertResult(op, [2, 3, 2], expected);
        AssertResult(aten, [2, 3, 2], expected);
    }

    [Fact]
    public void PositionalOmissionsInt32AndRawDataAreValidatedBeforeCompiling()
    {
        static TensorProto Raw(string name, params int[] values) => new()
        {
            Name = name, DataType = 6, Dims = { values.Length },
            RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(values.AsSpan()))
        };
        var starts = Raw("from", 0, 0, -1);
        var ends = Raw("to", 2, 3, int.MinValue);
        var steps = Raw("by", 1, 2, -1);
        string[] names = ["from", "to", "", "by"];
        var op = Assert.IsType<SliceOperation>(Normalize(names, [starts, ends, null, steps]));
        AssertResult(op, [2, 2, 4], [3, 2, 1, 0, 11, 10, 9, 8, 15, 14, 13, 12, 23, 22, 21, 20]);
        Assert.Null(Normalize(names, [null, ends, null, steps]));
        Assert.Null(Normalize(names, [starts, starts, null, steps]));
        Assert.Null(Normalize(names, [starts, ends, Raw("extra", 0), steps]));
        Assert.Null(Normalize(names, [starts, ends, null, Parameter("by", 1, 2, -1)]));
        Assert.Null(Normalize(names, [starts, ends, null, Raw("by", 1, 0, -1)]));
        Assert.Null(Normalize(names, [starts, ends, null, steps], 10));
        starts.Int32Data.Add(1);
        Assert.Null(Normalize(names, [starts, ends, null, steps]));
        starts.Int32Data.Clear();
        starts.RawData = ByteString.CopyFrom([1, 2]);
        Assert.Null(Normalize(names, [starts, ends, null, steps]));
        starts.Dims[0] = long.MaxValue;
        Assert.Null(Normalize(names, [starts, ends, null, steps]));
    }

    [Fact]
    public void RejectConflictingAxesOversizedStridesAndDynamicInputs()
    {
        var p = Parameter("from", 0, 1);
        var q = Parameter("to", 1, 2);
        string[] names = ["from", "to", "axes", "steps"];
        Assert.Null(Normalize(names, [p, q, Parameter("axes", 2, -1), Parameter("steps", 1, 1)]));
        Assert.Null(Normalize(names, [p, q, Parameter("axes", 2, 0), Parameter("steps", 1, long.MinValue)]));
        Assert.Null(Normalize(names, [p, q, Parameter("axes", 1), Parameter("steps", 1, 1)]));
        Assert.Null(Normalize(names, [p, q, Parameter("axes", 2, -4), Parameter("steps", 1, 1)]));
        Assert.Null(Normalize(names, [p, q, Parameter("axes", 1, 2), null]));
        Assert.Null(Normalize(names, []));
        Assert.Throws<InvalidDataException>(() => new SliceOperation(3, [0], [1], [1], [long.MaxValue]));
        Assert.Throws<InvalidDataException>(() => Bind("slice", "Tensor", new AtenInteger("start", 5)));
        Assert.Throws<InvalidDataException>(() => Bind("narrow", "", new AtenInteger("dim", 2),
            new AtenInteger("start", 2), new AtenInteger("length", long.MaxValue)));
        Assert.Throws<NotSupportedException>(() => Bind("slice", "Tensor", new AtenInteger("step", -1)));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.Bind(AtenOperations.Resolve("slice", "Tensor")!, [Input], new()));
    }

    [Fact]
    public void MaskedFillAndTakeRequireACompatibleScalarMaskAndAxis()
    {
        var fill = AtenOperations.Resolve("masked_fill", "Tensor")!;
        TensorSpec mask = new(ScalarType.Bool, [3, 1]);
        TensorSpec scalar = new(ScalarType.Float32, []);
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(fill, [Input, Input, scalar], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(fill, [Input, mask, Input], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(fill,
            [Input, new(ScalarType.Bool, [2, 4]), scalar], new()));
        var binding = AtenOperations.BindCall(fill, [Input, mask, scalar], new());
        Assert.Equal(OperationKind.Where, binding.Operation.Kind);
        Assert.Equal([1, 2, 0], binding.Operands);
        var take = AtenOperations.Resolve("take_along_dim", "")!;
        TensorSpec indices = new(ScalarType.Int64, [2, 3, 2]);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(take, [Input, indices], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(take, [Input, indices],
            new(new AtenInteger("dim", 2_000_000_000))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(take, [Input, new(ScalarType.Int64, [1, 3, 2])],
            new(new AtenInteger("dim", -1))));
    }

    [Fact]
    public void NegativeSingleIndicesDropOnlyOneAxisAndNarrowPreservesRank()
    {
        var select = Bind("select", "int", new AtenInteger("dim", -2), new AtenInteger("index", -1));
        var narrow = Bind("narrow", "", new AtenInteger("dim", 1), new AtenInteger("start", -1),
            new AtenInteger("length", 1));
        float[] expected = [8, 9, 10, 11, 20, 21, 22, 23];
        AssertResult(select, [2, 4], expected);
        AssertResult(narrow, [2, 1, 4], expected);
        AssertResult(Bind("flip", "", new AtenIntegers("dims", [-1, 0])), [2, 3, 4],
            [15, 14, 13, 12, 19, 18, 17, 16, 23, 22, 21, 20, 3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8]);
    }

    private static SliceOperation Bind(string name, string overload, params AtenArgument[] args) =>
        Assert.IsType<SliceOperation>(AtenOperations.BindCall(AtenOperations.Resolve(name, overload)!,
            [Input], new(args), internalView: true).Operation);

    private static void AssertResult(SliceOperation operation, long[] shape, float[] expected)
    {
        Region Build(long budget) => new([Input], [new(operation, [0])], [1], budget);
        var region = Build(4096);
        Assert.Equal(shape, region.Values[^1].Dimensions);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
            [MemoryMarshal.AsBytes(Values.AsSpan()).ToArray()], default, default);
        Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors)).ToArray());
    }
}
