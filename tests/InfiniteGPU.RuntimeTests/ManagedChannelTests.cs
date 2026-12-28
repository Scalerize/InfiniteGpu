using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedChannelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScalarAndVectorLanesKeepChannelOrderAndScalePrecision(bool signed)
    {
        int n = Vector<byte>.Count + 3;
        var values = Enumerable.Range(0, 4 * n)
            .Select(i => (i % 7) * (i / n % 2 == 0 ? .25f : .5f)).ToArray();
        var input = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        double[] scales = [.25000000001, .5];
        long[] zeros = [signed ? -4 : 4, signed ? -3 : 3];
        byte[][] data = [input, MemoryMarshal.AsBytes(scales.AsSpan()).ToArray(), MemoryMarshal.AsBytes(zeros.AsSpan()).ToArray()];
        var program = new Region([new(ScalarType.Float32, [2, 2, n]), new(ScalarType.Float64, [2]), new(ScalarType.Int64, [2])],
            [new(new QuantizedTensorOperation(AffineFunction.ChannelQuantize, signed, channelAxis: 1), [0, 1, 2]),
             new(new QuantizedTensorOperation(AffineFunction.Dequantize, signed), [3]),
             new(new QuantizedTensorOperation(AffineFunction.Storage, signed), [3]),
             new(new QuantizedTensorOperation(AffineFunction.ChannelScales, signed), [3]),
             new(new QuantizedTensorOperation(AffineFunction.ChannelZeroPoints, signed), [3])],
            [3, 4, 5, 6, 7], 4096);
        Assert.Equal(2 * AffineParameters.PrefixBytes + values.Length, program.Values[3].Bytes);
        Assert.Equal(2L * sizeof(double), program.Values[6].PhysicalPort().Bytes);
        Assert.True(program.Values[6].PhysicalPort().Dimensions.AsSpan().SequenceEqual([2L, 8L]));
        var wire = RegionModel.CompileCpu(program, default);
        var model = ModelProto.Parser.ParseFrom(wire);
        var restored = RegionModel.ReadCpu(model, wire, 4096, default);
        for (int i = 0; i < program.Values.Length; ++i) Assert.True(restored.Values[i].Matches(program.Values[i]));
        RegionPackage.Validate(restored, data, default);
        var tensors = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors;
        Assert.Equal(input, tensors[1]);
        Assert.Equal(data[1], tensors[3]);
        Assert.Equal(data[2], tensors[4]);
        for (int i = 0; i < values.Length; ++i)
            Assert.Equal(unchecked((byte)(i % 7 + zeros[i / n % 2])), tensors[2][i]);
        var encoded = new FxTensor(signed ? FxElementType.QInt8 : FxElementType.QUInt8, [2, 2, n], tensors[0]) { ChannelAxis = 1 };
        encoded.Validate();
        var invalid = (byte[])encoded.Data.Clone();
        BitConverter.GetBytes(double.NaN).CopyTo(invalid, AffineParameters.PrefixBytes);
        Assert.Throws<InvalidDataException>(() => (encoded with { Data = invalid }).Validate());
        Assert.Throws<InvalidDataException>(() => RegionPackage.Validate(
            new Region([program.Values[3]], [new(new QuantizedTensorOperation(AffineFunction.Storage, signed), [0])], [1], 4096),
            [invalid], default));
        Assert.Throws<InvalidDataException>(() => (encoded with { ChannelAxis = 3 }).Validate());
    }

    [Fact]
    public void PrivateQuantizedWritesRequireTheSameArgumentsAndUnobservableStorage()
    {
        static AtenArguments Options(double scale) => new(new AtenNumber("scale", scale), new AtenInteger("zero_point", 3),
            new AtenType("dtype", ScalarType.Int8));
        var source = new FxTensor(FxElementType.Float32, [2], new byte[8]);
        var seed = new FxStep(FxOp.Aten, 0, Call: new("quantize_per_tensor", "", [0], Options(.5)));
        var write = new FxStep(FxOp.Aten, 0, Call: new("quantize_per_tensor", "out", [0, 1], Options(.5)));
        var copy = new FxStep(FxOp.Aten, 2, Call: new("clone", "", [2], new()));
        var plan = new FxRegion(0, 1, [seed, write, copy], [3]);
        var binding = FxBinding.ForExecution(plan, [source], 256, false, default);
        Assert.Equal(2, binding.Program.Steps.Length);
        var stale = seed with { Call = seed.Call! with { Arguments = Options(.25) } };
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(
            plan with { Steps = [stale, write, copy] }, [source], 256, false, default));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(
            plan with { Outputs = [1, 3] }, [source], 256, false, default));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan, [source], 256, true, default));
    }

    [Fact]
    public void ListSlotsAreCountedAndCannotSelectNonexistentParameters()
    {
        var encode = new QuantizedTensorOperation(AffineFunction.QuantizeWithInputs, true, parameterIndex: 1, parameterCount: 2);
        Assert.Throws<InvalidDataException>(() => new QuantizedTensorOperation(AffineFunction.QuantizeWithInputs, true,
            parameterIndex: 2, parameterCount: 2));
        Assert.Throws<InvalidDataException>(() => new QuantizedTensorOperation(AffineFunction.Quantize, true,
            parameterIndex: 0, parameterCount: 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(encode, [new(ScalarType.Float32, [2]),
            new(ScalarType.Float32, [2]), new(ScalarType.Int64, [1])]));
        var program = new Region([new(ScalarType.Float32, [2]), new(ScalarType.Float32, [2]), new(ScalarType.Int64, [2])],
            [new(encode, [0, 1, 2])], [3], 512);
        var wire = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 512, default);
        byte[][] data = [[.. BitConverter.GetBytes(1f), .. BitConverter.GetBytes(-1f)],
            [.. BitConverter.GetBytes(.125f), .. BitConverter.GetBytes(.5f)],
            [.. BitConverter.GetBytes(2L), .. BitConverter.GetBytes(-3L)]];
        var actual = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        Assert.Equal(new AffineParameters(.5, -3, true), AffineParameters.Read(actual, true));
        Assert.Equal(new byte[] { 255, 251 }, actual[AffineParameters.PrefixBytes..]);
    }

    [Fact]
    public void CpuFourBitProductConsumesOnlyTheLogicalWeightProducerAndPreservesGroupScales()
    {
        var activation = new FxTensor(FxElementType.Float32, [1, 64],
            MemoryMarshal.AsBytes(Enumerable.Repeat(1f, 64).ToArray().AsSpan()).ToArray());
        var codes = new FxTensor(FxElementType.Int32, [32, 64],
            MemoryMarshal.AsBytes(Enumerable.Repeat(10, 32 * 64).ToArray().AsSpan()).ToArray());
        var pairs = Enumerable.Range(0, 64).SelectMany(i => i < 32 ? new float[] { 1, 0 } : new float[] { .25f, -.25f }).ToArray();
        var metadata = new FxTensor(FxElementType.Float32, [2, 32, 2], MemoryMarshal.AsBytes(pairs.AsSpan()).ToArray());
        var pack = new FxStep(FxOp.Aten, 1, Call: new("_convert_weight_to_int4pack_for_cpu", "", [1],
            new(new AtenInteger("innerKTiles", 2))));
        var product = new FxStep(FxOp.Aten, 0, Call: new("_weight_int4pack_mm_for_cpu", "", [0, 3, 2],
            new(new AtenInteger("qGroupSize", 32))));
        var graph = new FxRegion(0, 3, [pack, product], [4]);
        var binding = FxBinding.ForExecution(graph, [activation, codes, metadata], 1 << 20, false, default);
        Assert.Single(binding.Program.Steps);
        Assert.Equal(ScalarType.Int32, binding.Program.Values[1].Type);
        Assert.Equal(0L, new MatrixLayout((MatrixRoutine)binding.Program.Steps[0].Operation,
            [.. binding.Program.Values.Take(3)]).Workspace);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        var output = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.All(MemoryMarshal.Cast<byte, float>(output).ToArray(), value => Assert.Equal(72f, value));
        var injected = product with { Call = product.Call! with { Slots = [0, 1, 2] } };
        var foreign = new FxTensor(FxElementType.UInt8, [32, 32], new byte[1024]);
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(
            new(0, 3, [injected], [3]), [activation, foreign, metadata], 1 << 20, false, default));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(
            graph with { Outputs = [3, 4] }, [activation, codes, metadata], 1 << 20, false, default));
        var bad = (byte[])codes.Data.Clone();
        bad[0] = 16;
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(restored.Steps[0].Operation,
            [.. restored.Values.Take(3)], [activation.Data, bad, metadata.Data], restored.Values[3], output, default));
    }

    [Fact]
    public void FunctionalObserverRetainsAllSixResultsAcrossThePhysicalTransport()
    {
        static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        static byte[] Integers(params int[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        var steps = Enumerable.Range(0, 6).Select(projection => new RegionStep(
            new MovingQuantization(.5f, -4, 3, 0, true, true, projection), [0, 1, 2, 3, 4, 5, 6])).ToArray();
        var region = new Region([new(ScalarType.Float32, [2, 3]), new(ScalarType.UInt8, [1]), new(ScalarType.Int32, [1]),
            new(ScalarType.Float32, [2]), new(ScalarType.Float32, [2]), new(ScalarType.Float32, [2]), new(ScalarType.Int32, [2])],
            steps, [7, 8, 9, 10, 11, 12], 4096);
        byte[][] data = [Floats(-4, 0, 3, -8, 0, 6), [1], Integers(1),
            Floats(0, 0), Floats(0, 0), Floats(1, 1), Integers(0, 0)];
        var original = data.Select(bytes => (byte[])bytes.Clone()).ToArray();
        var wire = RegionModel.CompileCpu(region, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 4096, default);
        for (int i = 0; i < steps.Length; ++i) Assert.Equal(steps[i].Operation, restored.Steps[i].Operation);
        var actual = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors;
        Assert.Equal(Floats(-2, 0, 1.5f, -4, 0, 3), actual[0]);
        Assert.Equal(new byte[] { 0, 1, 0, 0, 1, 0 }, actual[1]);
        Assert.Equal(Floats(-2, -4), actual[2]);
        Assert.Equal(Floats(1.5f, 3), actual[3]);
        Assert.Equal(Floats(.5f, 1), actual[4]);
        Assert.Equal(Integers(0, 0), actual[5]);
        for (int i = 0; i < data.Length; ++i) Assert.Equal(original[i], data[i]);
        data[1][0] = 0;
        data[2] = Integers(0);
        var disabled = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors;
        Assert.Equal(data[0], disabled[0]);
        Assert.All(disabled[1], value => Assert.Equal((byte)1, value));
        for (int i = 2; i < 6; ++i) Assert.Equal(data[i + 1], disabled[i]);
        Assert.Throws<InvalidDataException>(() => new MovingQuantization(1, -4, 3, 1, true, true, 0));
    }

    [Theory]
    [InlineData("_fused_moving_avg_obs_fq_helper", "")]
    [InlineData("_fused_moving_avg_obs_fq_helper", "out")]
    [InlineData("fused_moving_avg_obs_fake_quant", "")]
    public void ObserverUpdatesRequireFourDistinctUnobservableClones(string name, string overload)
    {
        FxTensor[] inputs = [
            new(FxElementType.Float32, [2], MemoryMarshal.AsBytes(new float[] { -2, 5 }.AsSpan()).ToArray()),
            new(FxElementType.Int32, [1], BitConverter.GetBytes(1)),
            new(FxElementType.Int32, [1], BitConverter.GetBytes(1)),
            new(FxElementType.Float32, [1], BitConverter.GetBytes(0f)),
            new(FxElementType.Float32, [1], BitConverter.GetBytes(0f)),
            new(FxElementType.Float32, [1], BitConverter.GetBytes(1f)),
            new(FxElementType.Int32, [1], BitConverter.GetBytes(0))
        ];
        var state = inputs.Select(t => (byte[])t.Data.Clone()).ToArray();
        int ports = name.StartsWith('_') ? 2 : 1;
        FxRegion Example(int overrideSlot = 7)
        {
            var steps = Enumerable.Range(3, 4).Select(Clone).ToList();
            if (overload == "out")
                foreach (var type in new[] { ScalarType.Float32, ScalarType.Bool })
                    steps.Add(new(FxOp.Aten, 0, Call: new("new_zeros", "", [0],
                        new(new AtenIntegers("size", [2]), new AtenType("dtype", type)))));
            int start = inputs.Length + steps.Count;
            int[] slots = [0, 1, 2, overrideSlot, 8, 9, 10, .. Enumerable.Range(11, start - 11)];
            var arguments = new AtenArguments(new AtenNumber("averaging_const", .5),
                new AtenInteger("quant_min", 0), new AtenInteger("quant_max", 7), new AtenInteger("ch_axis", 0));
            for (int i = 0; i < ports; ++i)
                steps.Add(new(FxOp.Aten, 0, Call: new FxAtenCall(name, overload, slots, arguments) { Output = i }));
            for (int i = 0; i < ports; ++i) steps.Add(Clone(start + i));
            return new(0, inputs.Length, steps, [.. Enumerable.Range(start + ports, ports)]);
        }
        static FxStep Clone(int i) => new(FxOp.Aten, i, Call: new("clone", "", [i], new()));
        FxBinding Bind(FxRegion graph) => FxBinding.ForExecution(graph, inputs, 4096, false, default);
        var region = Example();
        var bound = Bind(region);
        Assert.Equal(ports * 2, bound.Program.Steps.Length);
        Assert.All(bound.Program.Steps.Take(ports), s => Assert.IsType<MovingQuantization>(s.Operation));
        var actual = RegionRuntime.ManagedOnly.Execute(bound.Program, bound.Data, default, default).Tensors;
        Assert.Equal(new float[] { -1, 2.5f }, MemoryMarshal.Cast<byte, float>(actual[0]).ToArray());
        if (ports > 1) Assert.Equal(new byte[] { 0, 0 }, actual[1]);
        for (int i = 0; i < state.Length; ++i) Assert.Equal(state[i], inputs[i].Data);
        Assert.Throws<NotSupportedException>(() => Bind(Example(3)));
        Assert.Throws<NotSupportedException>(() => Bind(Example(8)));
        Assert.Throws<NotSupportedException>(() => Bind(region with { Outputs = [.. region.Outputs, 7] }));
        Assert.Throws<NotSupportedException>(() => Bind(region with { Steps = [.. region.Steps, Clone(10)] }));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(region, inputs, 4096, true, default));
    }

    [Fact]
    public void WrongChannelMetadataAndUntypedByteViewsAreRejected()
    {
        var channels = new TensorSpec(ScalarType.Int8, [2, 2], true, 0);
        Assert.False(channels.Matches(new(ScalarType.Int8, [2, 2], true, 1)));
        Assert.False(channels.Matches(new(ScalarType.Int8, [2, 2], true)));
        Assert.Throws<InvalidDataException>(() => new TensorSpec(ScalarType.Int8, [2, 2], true, 2));
        Assert.Throws<InvalidDataException>(() => new TensorSpec(ScalarType.Int8, [int.MaxValue / 2], true, 0));
        Assert.Throws<InvalidDataException>(() => FxTensor.ByteCount(FxElementType.QInt8, [FxTensor.MaximumBytes / 8], 0));
        Assert.Throws<InvalidDataException>(() => FxTensor.ByteCount(FxElementType.Int8, [2], 0));
        Assert.Throws<InvalidDataException>(() => new QuantizedTensorOperation(AffineFunction.Quantize, true, channelAxis: 0));
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.Identity),
            [new(ScalarType.Float64, [1])]));
        var operation = new QuantizedTensorOperation(AffineFunction.ChannelFromStorage, true, channelAxis: 1);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [new(ScalarType.Int8, [2, 3]),
            new(ScalarType.Float32, [2]), new(ScalarType.Int64, [3])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [new(ScalarType.Int8, [2, 3]),
            new(ScalarType.Float64, [3]), new(ScalarType.Float32, [3])]));
        var metadata = new TensorMetadata(channels, [2, 1], 0);
        Assert.Equal(AffineScheme.PerChannel, metadata.Read(TensorProperty.QuantizationScheme).Scheme);
        Assert.Equal(0L, metadata.Read(TensorProperty.ChannelAxis).Scalar.Integer);
        Assert.Throws<NotSupportedException>(() => metadata.Read(TensorProperty.QuantizationScale));
        Assert.Throws<NotSupportedException>(() => metadata.Read(TensorProperty.IsSigned));
    }
}
