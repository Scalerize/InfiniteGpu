using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class BlockedLayoutTests
{
    private static FxTensor F(params int[] dimensions) =>
        new(FxElementType.Float32, dimensions, new byte[dimensions.Aggregate(4, (bytes, length) => bytes * length)]);

    private static FxStep Call(string op, int[] ports, AtenArguments? args = null, string overload = "") =>
        new(FxOp.Aten, ports[0], Call: new(op, overload, ports, args ?? new()));
    private static FxStep Pack(int slot) => Call("to_mkldnn", [slot]);
    private static FxStep Dense(int slot) => Call("to_dense", [slot]);
    private static FxStep Linear(int slot) => Call("mkldnn_linear", [slot, 1]);

    private static FxBinding Bind(FxStep[] steps, FxTensor[] inputs, int[]? outputs = null, long budget = 1 << 20) =>
        FxBinding.ForExecution(new(0, inputs.Length, steps, outputs ?? [inputs.Length + steps.Length - 1]),
            inputs, budget, false, default);

    private static void Reject(FxStep[] steps, FxTensor[] inputs, int[]? outputs = null)
    {
        var failure = Record.Exception(() => Bind(steps, inputs, outputs));
        Assert.True(failure is InvalidDataException or NotSupportedException);
    }

    [Fact]
    public void InternalStorageUsesCommonDenseOperationsAndTheUsualBudget()
    {
        FxStep[] graph = [Pack(0), Linear(2), Dense(3)];
        FxTensor[] input = [F(2, 4), F(3, 4)];
        var program = Bind(graph, input).Program;
        Assert.All(program.Values, value => Assert.Equal(ScalarType.Float32, value.Type));
        Assert.Equal(OperationKind.Gemm, program.Steps[1].Operation.Kind);
        Assert.Equal("mkldnn_linear", program.Steps[1].Contract?.Schema?.Name);
        Assert.Equal(new long[] { 2, 3 }, program.Values[^1].Dimensions.ToArray());
        Assert.Equal((8L + 12 + 8 + 6 + 6) * sizeof(float), program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Bind(graph, input, budget: program.TensorBytes - 1));
    }

    [Fact]
    public void InternalLayoutsCannotEscapeOrBeForged()
    {
        FxTensor[] pair = [F(2, 4), F(3, 4)];
        Reject([Pack(0)], [F(2, 4)]);
        Reject([Linear(0), Dense(2)], pair);
        Reject([Pack(0), Linear(2), Dense(3)], pair, [2, 4]);
        Reject([Pack(0), Linear(2), Dense(3)], pair, [3, 4]);
        Reject([Pack(0), Call("clone", [1])], [F(2, 4)]);
        Reject([Pack(0), new FxStep(FxOp.Sin, 1)], [F(2, 4)]);
        Reject([Pack(0), Pack(1), Dense(2)], [F(2, 4)]);
        Reject([Pack(0), Dense(1)], [F(1, 1, 1, 1, 1, 1)]);
        Reject([Pack(0), Dense(1)], [new(FxElementType.Int32, [2], new byte[8])]);
        Reject([Call("to_mkldnn", [0], new(new AtenType("dtype", ScalarType.Int8))), Dense(1)], [F(2, 4)]);
        Reject([Pack(0), Call("to_mkldnn_backward", [2, 1])], pair);
    }

    [Fact]
    public void DestinationRequiresUnobservableMatchingFreshStorage()
    {
        static FxStep Out(int slot) => Call("mkldnn_linear", [2, 1, slot], overload: "out");
        FxTensor[] pair = [F(4, 4), F(4, 4)];
        FxStep[] graph = [Pack(0), Pack(0), Out(3), Dense(4)];
        var program = Bind(graph, pair).Program;
        Assert.Equal(3, program.Steps.Length);
        Assert.Equal("out", program.Steps[1].Contract?.Schema?.Overload);
        Reject(graph, pair, [3, 5]);
        Reject(graph, pair, [4, 5]);
        Reject(graph, [F(4, 4), F(3, 4)]);
        Reject([Pack(0), Out(0), Dense(3)], pair);
        Reject([Pack(0), Out(2), Dense(3)], pair);
        Reject([Pack(0), Pack(0), Out(3), Dense(4), Dense(3)], pair, [5, 6]);
        Reject([Pack(0), Pack(0), Out(3), Dense(4), Dense(4)], pair, [5, 6]);
    }

    [Fact]
    public void AdjointsRequireTheSamePrivatePoolingSourceAndWindows()
    {
        static AtenArguments Windows(long size) => new(new AtenIntegers("kernel_size", [size, size]),
            new AtenIntegers("stride", [1, 1]), new AtenIntegers("padding", [size / 2, size / 2]),
            new AtenIntegers("dilation", [1, 1]), new AtenFlag("ceil_mode", false));
        var source = F(1, 1, 5, 5);
        var delta = F(1, 1, 5, 5);
        FxStep Forward() => Call("mkldnn_max_pool2d", [2], Windows(3));
        FxStep Reverse(int input, long size) => Call("mkldnn_max_pool2d_backward", [3, 4, input], Windows(size));
        FxStep[] graph = [Pack(0), Pack(1), Forward(), Reverse(2, 3), Dense(5)];
        var program = Bind(graph, [source, delta]).Program;
        Assert.True(Assert.IsType<IndexedPooling>(program.Steps[2].Operation).Indices);
        Assert.Equal(ScalarType.Int64, program.Values[4].Type);
        Assert.IsType<IndexedPoolAdjoint>(program.Steps[3].Operation);
        Assert.Equal(new[] { 3, 2, 4 }, program.Steps[3].Inputs.ToArray());
        Reject(graph, [source, delta], [4, 6]);
        Reject([.. graph, Dense(4)], [source, delta], [6, 7]);
        Reject([Pack(0), Pack(1), Forward(), Reverse(3, 3), Dense(5)], [source, delta]);
        Reject([Pack(0), Pack(1), Forward(), Reverse(2, 1), Dense(5)], [source, delta]);
        Reject([Pack(0), Pack(1), Pack(0), Reverse(2, 3), Dense(5)], [source, delta]);
    }

    [Fact]
    public void TupleWritesRequireSeparatePrivateOutputsAndNoAlias()
    {
        var flags = new AtenArguments(new AtenFlag("bias_defined", true));
        var call = new FxAtenCall("mkldnn_linear_backward_weights", "out", [4, 3, 2, 5, 6], flags);
        FxTensor[] args = [F(2, 4), F(2, 3), F(3, 4)];
        FxStep[] Graph(FxAtenCall target) =>
        [
            Pack(0), Pack(1), Call("clone", [2]), Call("new_zeros", [2], new(new AtenIntegers("size", [3]))),
            new(FxOp.Aten, 4, Call: target), new(FxOp.Aten, 4, Call: target with { Output = 1 }),
            Call("clone", [7]), Call("clone", [8])
        ];
        var program = Bind(Graph(call), args, [9, 10]).Program;
        Assert.Equal(6, program.Steps.Length);
        Assert.Equal("out", program.Steps[2].Contract?.Schema?.Overload);
        Reject(Graph(call), args, [5, 9, 10]);
        Reject(Graph(call with { Slots = [4, 3, 2, 5, 5] }), args, [9, 10]);
        Reject(Graph(call with { Slots = [4, 3, 2, 2, 6] }), args, [9, 10]);
    }

    [Fact]
    public void UnsupportedGeometryFailsBeforeScheduling()
    {
        Reject([Pack(0), Call("mkldnn_reorder_conv2d_weight", [1],
            new(new AtenInteger("groups", 2))), Dense(2)], [F(2, 1, 3, 3)]);
        Reject([Pack(0), Call("mkldnn_reorder_conv3d_weight", [1]), Dense(2)], [F(2, 1, 3, 3)]);
        Reject([Pack(0), Call("mkldnn_adaptive_avg_pool2d", [1],
            new(new AtenIntegers("output_size", [2, 2]))), Dense(2)], [F(1, 1, 3, 3)]);
        Reject([Pack(0), Call("mkldnn_max_pool2d", [1], new(new AtenIntegers("kernel_size", [2, 2]),
            new AtenIntegers("dilation", [2, 2]))), Dense(2)], [F(1, 1, 6, 6)]);
        Reject([Pack(0), Call("mkldnn_linear_backward_input", [2, 1],
            new(new AtenIntegers("input_size", [2, 3]))), Dense(3)], [F(2, 3), F(3, 4)]);
    }
}

