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
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class NumericMaskTests(ITestOutputHelper log)
{
    [Fact]
    public void MaterializeAnExactNumericPredicateAfterBroadcast()
    {
        float[] x = [float.NaN, 1, -0f, .5f, float.NegativeInfinity, float.PositiveInfinity];
        float[] y = [.5f, 1, 0];
        OperationKind[] predicates = [OperationKind.Equal, OperationKind.Greater, OperationKind.GreaterOrEqual,
            OperationKind.Less, OperationKind.LessOrEqual, OperationKind.NotEqual];
        var steps = predicates.Select(op => new RegionStep(new NumericMask(op), [0, 1])).ToArray();
        Region Build(long budget) => new([new(ScalarType.Float32, [2, 3]), new(ScalarType.Float32, [3])],
            steps, [2, 3, 4, 5, 6, 7], budget);
        var region = Build(1024);
        Assert.Equal(222, region.TensorBytes);
        Assert.Equal(78, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        PortableRoundTrip.Check(region, RegionModel.Compile(region, default));
        static byte[] Bytes(params ReadOnlySpan<float> values) => MemoryMarshal.AsBytes(values).ToArray();
        byte[][] expected =
        [
            Bytes(0, 1, 1, 1, 0, 0), Bytes(0, 0, 0, 0, 0, 1), Bytes(0, 1, 1, 1, 0, 1),
            Bytes(0, 0, 0, 0, 1, 0), Bytes(0, 1, 1, 1, 1, 0), Bytes(1, 0, 0, 0, 1, 1)
        ];
        byte[][] inputs = [Bytes(x), Bytes(y)];
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, inputs, default, default);
        Assert.Equal(expected.Length, result.Tensors.Length);
        for (int i = 0; i < expected.Length; ++i) Assert.Equal(expected[i], result.Tensors[i]);
        StrictGpuOracle.VerifyIfRequested(log, region, inputs, expected);
    }

    [Fact]
    public void PreserveTheInfinitySignAndRejectUnrecognizedFlags()
    {
        var node = new NodeProto { OpType = "IsInf", Input = { "data" }, Output = { "result" } };
        var detect = new AttributeProto { Name = "detect_negative", Type = AttributeProto.Types.AttributeType.Int, I = 0 };
        node.Attribute.Add(detect);
        var positive = Assert.IsType<SignedInfinity>(OnnxOperations.Normalize(node, 20, 1));
        detect.Name = "detect_positive";
        var negative = Assert.IsType<SignedInfinity>(OnnxOperations.Normalize(node, 20, 1));
        Assert.True(positive.Positive);
        Assert.False(negative.Positive);
        detect.I = 2;
        Assert.Null(OnnxOperations.Normalize(node, 20, 1));
        var region = new Region([new(ScalarType.Float32, [5])],
            [new(positive, [0]), new(negative, [0]), new(new TensorOperation(OperationKind.IsFinite), [0])],
            [1, 2, 3], 512);
        Assert.Equal(50, region.TensorBytes);
        Assert.Equal(30, RegionWork.Estimate(region));
        float[] x = [float.PositiveInfinity, float.NegativeInfinity, float.NaN, 0, float.MaxValue];
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
            [MemoryMarshal.AsBytes(x.AsSpan()).ToArray()], default, default);
        Assert.Equal(new byte[] { 1, 0, 0, 0, 0 }, result.Tensors[0]);
        Assert.Equal(new byte[] { 0, 1, 0, 0, 0 }, result.Tensors[1]);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 1 }, result.Tensors[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrivateMaskRetainsItsSignatureAndCannotEscapeResizeRetypeOrBeTrained(bool output)
    {
        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        string name = output ? "eq" : "eq_";
        string overload = output ? "Tensor_out" : "Tensor";
        FxStep Write(int slot)
        {
            int[] operands = output ? [0, 1, slot] : [slot, 1];
            return new(FxOp.Aten, operands[0], Call: new(name, overload, operands, new()));
        }
        var program = new FxRegion(0, 2, [Clone(0), Write(2), Clone(3)], [4]);
        var x = new FxTensor(FxElementType.Float32, [2], new byte[8]);
        var y = new FxTensor(FxElementType.Float32, [2, 2], new byte[16]);
        var boolean = new FxTensor(FxElementType.Bool, [2], new byte[2]);
        var bound = new FxBinding(program, [x, x], 1024, default);
        var step = bound.Program.Steps[1];
        Assert.Equal(OperationKind.Equal, Assert.IsType<NumericMask>(step.Operation).Predicate);
        Assert.Same(AtenOperations.Resolve(name, overload), step.Contract?.Schema);
        Assert.Equal(ScalarType.Float32, bound.Program.Values[^1].Type);
        Assert.Throws<NotSupportedException>(() => new FxBinding(program, [x, y], 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(program, [boolean, boolean], 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(program, [x, x], 1024, default, RegionPhase.Forward));
        Assert.Throws<NotSupportedException>(() => new FxBinding(new(0, 2, [Write(0), Clone(2)], [3]), [x, x], 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(program with { Outputs = [2, 4] }, [x, x], 1024, default));
        Assert.Throws<NotSupportedException>(() => new FxBinding(program with { Outputs = [3] }, [x, x], 1024, default));
    }
}
