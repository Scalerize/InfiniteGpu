using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorMapTests
{
    [Theory]
    [InlineData(OperationKind.Rsqrt, 3 * 32)]
    [InlineData(OperationKind.Log2, 3 * 32 + 4)]
    [InlineData(OperationKind.Log10, 3 * 32 + 4)]
    [InlineData(OperationKind.Trunc, 4 * 32 + 8 + 4)]
    [InlineData(OperationKind.Frac, 5 * 32 + 8 + 4)]
    public void ComposedUnaryOperationsRetainTheMemoryAndMobileBoundaries(OperationKind kind, int bytes)
    {
        TensorRegion Build(int budget) => new([new TensorSpec(ScalarType.Float32, [2, 4])],
            [new(new TensorOperation(kind), [0])], [1], budget);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        var model = RegionModel.Compile(region, default);
        var parsed = ModelProto.Parser.ParseFrom(model);
        Assert.Equal(18L, Assert.Single(parsed.OpsetImport).Version);
        Assert.Null(OperationNames.Onnx("", kind.ToString()));
        Assert.All(parsed.Graph.Node, n => Assert.True(n.Domain == "" && n.OpType != kind.ToString()));
        PortableRoundTrip.Check(region, model);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(model, default));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorOperation(kind),
            [new TensorSpec(ScalarType.Bool, [1])]));
        var target = OrtRegionBackend.Cpu(1);
        float[] input = kind is OperationKind.Frac or OperationKind.Trunc
            ? [-1024.125f, -3.75f, -1, -.25f, 0, .125f, 2.75f, 4096.25f]
            : [1e-10f, .125f, .25f, .99f, 1, 1.01f, 8, 1024];
        var result = new RegionRuntime([target]).Execute(region, [MemoryMarshal.AsBytes(input.AsSpan()).ToArray()],
            new(Processor.Cpu, false), default);
        var values = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
        Assert.Equal(input.Length, values.Length);
        for (int i = 0; i < input.Length; ++i)
        {
            double x = input[i];
            double expected = kind switch
            {
                OperationKind.Rsqrt => 1 / Math.Sqrt(x),
                OperationKind.Log2 => Math.Log2(x),
                OperationKind.Log10 => Math.Log10(x),
                OperationKind.Trunc => Math.Truncate(x),
                OperationKind.Frac => x - Math.Truncate(x),
                _ => throw new InvalidOperationException()
            };
            double tolerance = kind is OperationKind.Frac or OperationKind.Trunc ? 0 : 2e-6 * (1 + Math.Abs(expected));
            Assert.True(Math.Abs(values[i] - expected) <= tolerance, $"{kind}({x}) expected {expected}, got {values[i]}");
        }
    }

    [Fact]
    public void TensorListProvenanceMustAgreeWithThePinnedOverload()
    {
        var map = Schema("_foreach_add", "List");
        var call = new FxAtenCall("add", "Tensor", [0, 1], new()) { MapSource = map };
        Assert.Same(map, call.MapSource);
        Assert.Same(Schema("add", "Tensor"), call.Resolve());
        Assert.Throws<InvalidDataException>(() => (call with { MapSource = Schema("_foreach_add", "Scalar") }).Resolve());
        Assert.Throws<InvalidDataException>(() => (call with { MapSource = Schema("_foreach_sub", "List") }).Resolve());
        Assert.Throws<InvalidDataException>(() => (call with { Map = new(map.Name, map.Overload, "0.0") }).Resolve());
        Assert.Throws<InvalidDataException>(() => (call with { MapSource = map with { } }).Resolve());
    }

    [Fact]
    public void RejectsWrongListLengthsOverloadsAndEffectsBeforeBinding()
    {
        Assert.True(AtenOperations.MayAliasInput(Schema("_assert_async", "")));
        var add = Schema("_foreach_add", "List");
        var scalar = Schema("_foreach_mul", "ScalarList");
        var norm = Schema("_foreach_norm", "Scalar");
        Assert.Null(AtenOperations.Kind(add with { }));
        var product = Schema("_foreach_addcmul_", "Tensor");
        Assert.Equal(OperationKind.AddCMul, AtenOperations.Kind(product));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(product,
            [[0, 1], [2, 3], [4, 5], [6, 7]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(product,
            [[0, 1], [2, 3], [4, 5], [0]], new()));
        var maximum = Schema("_foreach_max", "out");
        Assert.Equal(OperationKind.ReduceMax, AtenOperations.Kind(maximum));
        var expanded = AtenOperations.ExpandMap(maximum, [[0, 1], [2, 3]], new());
        Assert.Same(maximum, expanded.Source);
        Assert.Same(Schema("max", "unary_out"), expanded.Element);
        Assert.Equal([0, 2], expanded.Items[0].Slots);
        Assert.Equal([1, 3], expanded.Items[1].Slots);
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(maximum, [[0, 1], [2]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(maximum, [[0, 1], [2, 2]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(maximum, [[0, 1], [2, 0]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(add, [new(ScalarType.Float32, [1])], new()));
        Assert.Throws<InvalidDataException>(() => new FxAtenCall(add.Name, add.Overload, [0, 1], new()).Resolve());
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(add, [[], []], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(add, [new int[65], new int[65]], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(add, [[0, 1], [1]], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(add, [[0], [-1]], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(add, [[0]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(add, [[0], [1]],
            new(new AtenInteger("alpha", 2))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(scalar, [[0, 1]], new(),
            [new AtenNumber("scalars", 1)]));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(scalar, [[0]], new(),
            [new AtenNumber("other", 1)]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(scalar, [[0]], new(),
            [new AtenNumber("scalars", double.NaN)]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(scalar, [[0]], new(),
            [new AtenInteger("scalars", 16777217)]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(norm, [[0]],
            new(new AtenNumber("ord", 1))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(norm, [[0]],
            new(new AtenType("dtype", ScalarType.Int64))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(Schema("_foreach_lerp", "List"),
            [[0, 1], [2, 3], [4]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(Schema("_foreach_addcmul", "Scalar"),
            [[0], [1], [2]], new(new AtenNumber("value", double.MaxValue))));
    }

    [Theory]
    [InlineData("_foreach_addcmul", OperationKind.AddCMul)]
    [InlineData("_foreach_addcdiv", OperationKind.AddCDiv)]
    public void VectorScaleIsALiveInputAndLaneIsPartOfTheProgram(string name, OperationKind kind)
    {
        var source = Schema(name, "Tensor");
        var map = AtenOperations.ExpandMap(source, [[0, 0], [1, 1], [2, 2], [3]], new());
        var a = new TensorSpec(ScalarType.Float32, []);
        TensorSpec[] shapes = [a, a, a, new(ScalarType.Float32, [2])];
        var first = AtenOperations.BindScaledElement(source, map.Element, shapes, 0, 2);
        var second = AtenOperations.BindScaledElement(source, map.Element, shapes, 1, 2);
        Assert.NotEqual(first.Operation, second.Operation);
        Assert.Equal(4, first.Operands.Length);
        Assert.Throws<InvalidDataException>(() =>
            AtenOperations.BindScaledElement(source, map.Element, shapes, 2, 2));
        Assert.Throws<InvalidDataException>(() =>
            AtenOperations.BindScaledElement(source, map.Element, shapes, 0, 1));
        Assert.Throws<InvalidDataException>(() =>
            AtenOperations.BindScaledElement(source, map.Element, [a, a, a, new(ScalarType.Float32, [1, 2])], 0, 2));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindScaledElement(source, map.Element, [a, a, a, new(ScalarType.Int64, [2])], 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScaledAddition(kind, .5f, 0, 2));
        const int budget = 5 * sizeof(float) + 4 * sizeof(float) + sizeof(long);
        TensorRegion Build(AtenBinding binding, int bytes = budget) =>
            new(shapes, [new(binding.Operation, [.. binding.Operands])], [4], bytes);
        Assert.Throws<InvalidDataException>(() => Build(first, budget - 1));
        var left = Build(first);
        Assert.Equal(budget, left.TensorBytes);
        var right = Build(second);
        var bytes = RegionModel.Compile(left, default);
        Assert.False(bytes.SequenceEqual(RegionModel.Compile(right, default)));
        var model = ModelProto.Parser.ParseFrom(bytes);
        Assert.Equal("Gather", model.Graph.Node[0].OpType);
        Assert.Equal(0L, Assert.Single(Assert.Single(model.Graph.Initializer).Int64Data));
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        float Evaluate(TensorRegion region, float start, float end)
        {
            byte[][] inputs = [BitConverter.GetBytes(2f), BitConverter.GetBytes(3f), BitConverter.GetBytes(4f),
                [.. BitConverter.GetBytes(start), .. BitConverter.GetBytes(end)]];
            return BitConverter.ToSingle(Assert.Single(runtime.Execute(region, inputs, new(Processor.Cpu, false), default).Tensors));
        }
        float multiplier = kind == OperationKind.AddCMul ? 12 : .75f;
        Assert.Equal(2 - 2 * multiplier, Evaluate(left, -2, 3));
        Assert.Equal(2 + 3 * multiplier, Evaluate(right, -2, 3));
        Assert.Equal(2 + 5 * multiplier, Evaluate(left, 5, 6));
        FxAtenCall call = new(map.Element.Name, map.Element.Overload, [0, 1, 2, 3], new())
            { MapSource = source, Output = 0, Parts = 2 };
        FxTensor[] tensors = [.. shapes.Select(t => new FxTensor(FxElementType.Float32,
            t.Dimensions.Select(n => (int)n).ToArray(), new byte[t.Bytes]))];
        FxBinding Bind(FxAtenCall typed, RegionPhase phase) => new(
            new(0, 4, [new(FxOp.Aten, 0, Call: typed)], [4]), tensors, 128, default, phase);
        Assert.Throws<InvalidDataException>(() => Bind(call with { Output = 2 }, RegionPhase.Inference));
        Assert.Throws<InvalidDataException>(() => Bind(call with { Parts = 0 }, RegionPhase.Inference));
        Assert.Throws<NotSupportedException>(() => Bind(call, RegionPhase.Forward));
    }

    [Fact]
    public void SharedTensorScalarMustActuallyBeScalarEvenAfterDeserialization()
    {
        var source = Schema("_foreach_add", "Tensor");
        var map = AtenOperations.ExpandMap(source, [[0, 1], [2]], new());
        Assert.Equal([0, 2], map.Items[0].Slots);
        Assert.Equal([1, 2], map.Items[1].Slots);
        Assert.Throws<InvalidDataException>(() => AtenOperations.ExpandMap(source, [[0, 1], [2, 2]], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(source, [[0, 1], [2]],
            new(new AtenInteger("alpha", 2))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.ExpandMap(Schema("_foreach_copy", ""),
            [[0, 1], [2, 3]], new(new AtenFlag("non_blocking", true))));
        var calls = map.Items.Select(i => new FxStep(FxOp.Aten, i.Slots[0], Call:
            new(map.Element.Name, map.Element.Overload, i.Slots, i.Arguments) { MapSource = map.Source })).ToArray();
        var graph = new FxRegion(0, 3, calls, [3, 4]);
        var x = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(2f));
        var y = new FxTensor(FxElementType.Float32, [2], new byte[8]);
        Assert.Throws<NotSupportedException>(() => new FxBinding(graph, [x, y, x], 1024, default));
        _ = new FxBinding(graph, [x, y, x with { Shape = [] }], 1024, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ListUpdatesNeedDistinctPrivateStorageAndOneUnaliasedReadPerDestination(bool output)
    {
        var source = output ? Schema("_foreach_add", "List_out") : Schema("_foreach_add_", "List");
        Assert.Same(Schema("_foreach_add", "List"), AtenOperations.FunctionalEquivalent(source));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(source, [], new()));
        AtenTensorMap Expand(int[] destination) =>
            AtenOperations.ExpandMap(source, output ? [[0, 1], [2, 3], destination] : [destination, [2, 3]], new());
        Assert.Throws<NotSupportedException>(() => Expand([4, 4]));
        Assert.Throws<NotSupportedException>(() => Expand([3, 4]));
        Assert.Throws<InvalidDataException>(() => Expand([4]));
        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        static FxStep[] Writes(AtenTensorMap map) => [.. map.Items.Select(i => new FxStep(FxOp.Aten,
            i.Slots[0], Call: new(map.Element.Name, map.Element.Overload, i.Slots, i.Arguments) { MapSource = map.Source }))];
        FxTensor[] tensors = [.. Enumerable.Range(1, 4).Select(v =>
            new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes((float)v)))];
        var writes = Writes(Expand([4, 5]));
        FxStep[] steps = [Clone(0), Clone(1), .. writes, Clone(6), Clone(7)];
        var region = new FxRegion(0, 4, steps, [8, 9]);
        var bound = new FxBinding(region, tensors, 1024, default);
        Assert.Same(source, bound.Program.Steps[2].Contract?.Schema);
        Assert.Same(source, bound.Program.Steps[3].Contract?.Schema);
        Assert.Throws<NotSupportedException>(() => new FxBinding(region, tensors, 1024, default, RegionPhase.Forward));
        Assert.Throws<NotSupportedException>(() => new FxBinding(region, tensors, 1024, default, RegionPhase.Backward));
        Assert.Throws<NotSupportedException>(() => new FxBinding(region with { Outputs = [4, 8, 9] },
            tensors, 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(region with { Outputs = [6, 9] },
            tensors, 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(region with { Steps = [.. steps, Clone(6)] },
            tensors, 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(region with
        {
            Steps = [output ? Clone(1) : new FxStep(FxOp.Transpose2D, 0), Clone(1), .. writes, Clone(6), Clone(7)]
        }, tensors, 1024, default));
        if (!output)
            Assert.Throws<NotSupportedException>(() => new FxBinding(new FxRegion(0, 4,
                [.. Writes(Expand([0, 1])), Clone(4), Clone(5)], [6, 7]), tensors, 1024, default));
        var wider = new FxTensor(FxElementType.Float32, [2], new byte[8]);
        Assert.Throws<NotSupportedException>(() => new FxBinding(region, [tensors[0], tensors[1], wider, tensors[3]],
            1024, default));
    }

    [Theory]
    [InlineData(OperationKind.AddCMul)]
    [InlineData(OperationKind.AddCDiv)]
    [InlineData(OperationKind.Lerp)]
    public void TernaryOperationsBroadcastAcrossThreeDifferentAxes(OperationKind kind)
    {
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 1, 1]), new(ScalarType.Float32, [3, 1]),
            new(ScalarType.Float32, [4])];
        float[] a = [1.5f, -2.75f], b = [-2.5f, -.5f, 4], c = [.25f, -.75f, 1, 2];
        PortableOperation operation = kind == OperationKind.Lerp
            ? new TensorOperation(kind) : new ScaledAddition(kind, -.125f);
        TensorRegion Build(long budget) => new(inputs, [new(operation, [0, 1, 2])], [3], budget);
        var region = Build(4096);
        Assert.Equal([2L, 3L, 4L], region.Values[^1].Dimensions.ToArray());
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [inputs[0], inputs[1], new(ScalarType.Float32, [2, 3])]));
        var model = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, model);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(model, default));
        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
            [Bytes(a), Bytes(b), Bytes(c)], default, default);
        var values = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
        Assert.Equal(24, values.Length);
        int i = 0;
        foreach (float x in a)
            foreach (float y in b)
                foreach (float z in c)
                {
                    double expected = kind switch
                    {
                        OperationKind.AddCMul => x - .125 * y * z,
                        OperationKind.AddCDiv => x - .125 * y / z,
                        _ => x * (1d - z) + y * z
                    };
                    Assert.True(Math.Abs(values[i++] - expected) < 1e-6);
                }
    }

    private static LibrarySchema Schema(string name, string overload) =>
        AtenOperations.Resolve(name, overload) ?? throw new InvalidDataException(name);
}
