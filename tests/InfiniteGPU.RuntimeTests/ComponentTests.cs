using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ComponentTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] indices) => MemoryMarshal.AsBytes(indices.AsSpan()).ToArray();

    [Fact]
    public void ModeChoosesSmallestTieAndLastIndexOnOriginalAxis()
    {
        var mode = new OrderStatistic(0, null, false, false, false, true);
        var indices = new OrderStatistic(0, null, false, false, true, true);
        var x = new TensorSpec(ScalarType.Float32, [4,3]);
        var region = new Region([x], [new(mode,[0]), new(indices,[0])], [1,2], 4096);
        Assert.True(region.SharesOrder(1));
        byte[][] data = [Raw(2,7,3, 1,4,0, 1,5,0, 2,1,-1)];
        var actual = Cpu.Execute(region, data, default, default).Tensors;
        Assert.Equal(Raw(1,1,0), actual[0]);
        Assert.Equal(Longs(2,3,2), actual[1]);
        Assert.Throws<InvalidDataException>(() => new OrderStatistic(0, 1, false, false, true, true));
        Assert.Throws<InvalidDataException>(() => new Region([x], [new(mode,[0]), new(indices,[0])],
            [1,2], region.TensorBytes - 1));
        Assert.Throws<NotSupportedException>(() => new OrderStatisticLayout(mode, new(ScalarType.Float32, [9])));
        Assert.Throws<NotSupportedException>(() => region.ValidateIndexedInputs([Raw(InvalidSamples())], default));

        static float[] InvalidSamples() => [float.NaN, ..new float[11]];
    }

    [Fact]
    public void CountsAreValidatedBeforeWritingAndCanBroadcastAcrossTheSelectedAxis()
    {
        var input = new TensorSpec(ScalarType.Float32, [2,3,2]);
        var counts = new TensorSpec(ScalarType.Int64, [3]);
        var data = Raw(1,2, 3,4, 5,6, 7,8, 9,10, 11,12);
        var op = new TensorRepeats(3, false, -2);
        var region = new Region([input, counts], [new(op,[0,1])], [2], 4096);
        byte[] destination = Enumerable.Repeat((byte)77, input.Bytes).ToArray();
        foreach (var lengths in new[] { Longs(-1,4,0), Longs(long.MaxValue,1,0), Longs(1,1,0), Longs(2,2,0) })
        {
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([data,lengths], default));
            Assert.Throws<InvalidDataException>(() =>
                ManagedArithmetic.Run(op, [input,counts], [data,lengths], input, destination, default));
            Assert.All(destination, b => Assert.Equal(77, b));
        }
        byte[][] valid = [data,Longs(1,0,2)];
        Assert.Throws<OperationCanceledException>(() => region.ValidateIndexedInputs(valid, new(true)));
        Assert.Equal(Raw(1,2,5,6,5,6,7,8,11,12,11,12), Assert.Single(Cpu.Execute(region, valid, default, default).Tensors));

        var scalar = new TensorSpec(ScalarType.Int64, []);
        var expansion = new Region([new(ScalarType.Float32, [2,2]), scalar],
            [new(new TensorRepeats(8,false), [0,1])], [2], 4096);
        Assert.Equal(Raw(0,0,-0f,-0f,1,1,-2,-2),
            Assert.Single(Cpu.Execute(expansion, [Raw(0,-0f,1,-2),Longs(2)], default, default).Tensors));
        var schema = AtenOperations.Resolve("repeat_interleave", "self_Tensor")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, [input,counts], new()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(65539)]
    public void MantissaAndExponentMatchScalarBitsOnNormalsSubnormalsAndExceptions(int length)
    {
        int[] edge = [0, int.MinValue, 1, -1, 0x7FFFFF, 0x800000, int.MaxValue, 0x7F800000,
            unchecked((int)0xFF800000), unchecked((int)0xFFCAF00D), 0x7F7FFFFF, unchecked((int)0x80000002)];
        int[] samples = new int[length], fraction = new int[length], exponent = new int[length];
        var random = new Random(139);
        random.NextBytes(MemoryMarshal.AsBytes(samples.AsSpan()));
        edge.AsSpan(0, Math.Min(edge.Length, length)).CopyTo(samples);
        ManagedArithmetic.Decompose(samples, fraction, false, default);
        ManagedArithmetic.Decompose(samples, exponent, true, default);
        for (int i = 0; i < length; ++i)
        {
            float value = BitConverter.Int32BitsToSingle(samples[i]);
            int expected = value == 0 || !float.IsFinite(value) ? 0 : MathF.ILogB(value) + 1;
            int bits = expected == 0 ? samples[i] : BitConverter.SingleToInt32Bits(MathF.ScaleB(value, -expected));
            Assert.Equal(expected, exponent[i]);
            Assert.Equal(bits, fraction[i]);
        }
        ManagedArithmetic.Decompose(samples, fraction, true, default, ucrt: true);
        for (int i = 0; i < samples.Length; ++i)
            Assert.Equal(float.IsFinite(BitConverter.Int32BitsToSingle(samples[i])) ? exponent[i] : -1, fraction[i]);
        Assert.Throws<OperationCanceledException>(() => ManagedArithmetic.Decompose(samples, fraction, false, new(true)));
    }

    [Fact]
    public void ProbesCoverManagedWireContractsAndBothModalOutputs()
    {
        var probes = ProbeKind.All().Where(p => p.TensorLengths || p.FrequencyMode ||
            p.Operation == OperationKind.Frexp).ToArray();
        Assert.Equal(6, probes.Distinct().Count());
        foreach (var key in probes)
        {
            var sample = new CalibrationProbe(key, 5);
            var (input, expected) = sample.Data(3);
            var program = sample.Program;
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            if (!key.FrequencyMode)
            {
                var bytes = RegionModel.CompileCpu(program, default);
                program = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(bytes), bytes, program.TensorBytes, default);
                RegionPackage.Validate(program, input, default);
            }
            Assert.Equal(expected, Assert.Single(Cpu.Execute(program, input, default, default).Tensors));
        }
    }
}
