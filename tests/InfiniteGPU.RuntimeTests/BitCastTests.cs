using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class BitCastTests
{
    internal static byte[] Reference(byte[][] inputs)
    {
        float[] values = MemoryMarshal.Cast<byte, float>(Assert.Single(inputs)).ToArray();
        int[] bits = Array.ConvertAll(values, BitConverter.SingleToInt32Bits);
        return MemoryMarshal.AsBytes(bits.AsSpan()).ToArray();
    }

    [Fact]
    public void ReinterpretationIsBitExactAndDoesNotAliasTheCaller()
    {
        int[] bits = [0, int.MinValue, 0x7f800000, unchecked((int)0xff800000),
            0x7fc00085, unchecked((int)0xffc00012), 1, -1];
        byte[][] data = [MemoryMarshal.AsBytes(bits.AsSpan()).ToArray()];
        var model = Source((int)ScalarType.Int32);
        var operation = Assert.IsType<TensorBitCast>(OnnxOperations.Normalize(model, 26, 2));
        var region = new Region([new(ScalarType.Float32, [2, 4])],
            [new(operation, [0]), new(new TensorBitCast(ScalarType.Float32), [1])], [1, 2], 96);
        var exported = RegionModel.Build(region, default);
        Assert.Equal(26, Assert.Single(exported.OpsetImport).Version);
        Assert.All(exported.Graph.Node, node => Assert.Equal("BitCast", node.OpType));
        var result = Execute(region, data);
        Assert.Equal(Reference(data), result.Tensors[0]);
        Assert.Equal(data[0], result.Tensors[1]);
        Assert.NotSame(data[0], result.Tensors[0]);
        Assert.NotSame(result.Tensors[0], result.Tensors[1]);
        Assert.All(region.Values, tensor => Assert.Equal(new long[] { 2, 4 }, tensor.Dimensions));
        Assert.Throws<InvalidDataException>(() => new Region([new(ScalarType.Float32, [2, 4])],
            [new(operation, [0])], [1], 63));
    }

    [Fact]
    public void ReimportPreservesSignAndNanPayloads()
    {
        var schema = Assert.IsType<LibrarySchema>(LibrarySchemas.Standard.Onnx(new("", "BitCast", 26)));
        var example = OnnxRevisionCase.Create(schema, OperationKind.BitCast, 26,
            ProbeKind.All().ToLookup(p => p.Operation));
        Assert.Equal(ScalarType.Float32, example.Rebound.Values[0].Type);
        Assert.Equal(ScalarType.Int32, example.Rebound.Values[1].Type);
        var bits = MemoryMarshal.Cast<byte, int>(Assert.Single(example.Inputs).AsSpan());
        for (int i = 0; i < bits.Length; ++i)
            bits[i] = i % 2 == 0 ? 0x7fc00000 + i : int.MinValue | (i - 1);
        var actual = Assert.Single(Execute(example.Rebound, example.Inputs).Tensors);
        Assert.Equal(Reference(example.Inputs), actual);
    }

    [Fact]
    public void EveryAdmittedPairHasItsOwnBitExactCalibration()
    {
        var cases = ProbeKind.All().Where(p => p.Operation == OperationKind.BitCast).ToArray();
        Assert.Equal(20, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var probe = new CalibrationProbe(key, 8);
            Assert.Equal(key, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (data, expected) = probe.Data(2);
            var result = Execute(probe.Program, data);
            Assert.Equal(expected, Assert.Single(result.Tensors));
            Assert.Equal(key.Output, probe.Program.Values[1].Type);
            if (key.Type is ScalarType.Complex64 or ScalarType.Float64 ||
                key.Output is ScalarType.Complex64 or ScalarType.Float64)
                Assert.Throws<NotSupportedException>(() => RegionModel.Build(probe.Program, default));
        }
    }

    [Fact]
    public void WidthChangesPackedScalesAndNoncanonicalBooleansAreRejected()
    {
        foreach (long target in new[] { -1L, 0, (long)ScalarType.String, (long)ScalarType.Float16, (1L << 32) + 1 })
            Assert.Null(OnnxOperations.Normalize(Source(target), 26, 2));
        var missing = Source(1);
        missing.Attribute.Clear();
        Assert.Null(OnnxOperations.Normalize(missing, 26, 2));
        var malformed = Source(1);
        malformed.Attribute[0].Type = Attr.Float;
        Assert.Null(OnnxOperations.Normalize(malformed, 26, 2));
        Assert.Null(OnnxOperations.Normalize(Source(1), 25, 2));
        Reject(new(ScalarType.Float32, [4]), ScalarType.Int64);
        Reject(new(ScalarType.UInt8, [4]), ScalarType.Bool);
        Reject(new(ScalarType.Int8, [4], true), ScalarType.UInt8);
        Reject(new(ScalarType.Int64, [2, 2]), ScalarType.Float64);

        static void Reject(TensorSpec input, ScalarType target) =>
            Assert.Throws<InvalidDataException>(() => new Region([input],
                [new(new TensorBitCast(target), [0])], [1], 1024));
    }

    private static RegionResult Execute(Region program, byte[][] data) =>
        new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default);

    [Fact]
    public void OneBitOfDriftCannotQualifyEvenWhenTheFloatingPointValueIsClose()
    {
        var program = new Region([new(ScalarType.Int32, [8])],
            [new(new TensorBitCast(ScalarType.Float32), [0])], [1], 64);
        var calibration = RegionCalibration.Measure([new(new CorruptingBackend(), 1 << 20)],
            new(Processor.Gpu, true), default, program);
        Assert.Equal(2, calibration.Measurements.Length);
        Assert.All(calibration.Measurements, m => Assert.Equal(ProbeStatus.InvalidResult, m.Status));
        Assert.Throws<NotSupportedException>(() => calibration.CreatePlanner());
    }

    private sealed class CorruptingBackend : IRegionBackend, ICompiledRegion
    {
        public ExecutionTarget Target { get; } = new(Processor.Gpu, "Test");
        public ExecutionTarget? ObservedTarget => Target;
        public ICompiledRegion Compile(Region region, CancellationToken cancellation) => this;
        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation)
        {
            byte[] copy = [.. inputs[0]];
            copy[0] ^= 1;
            return [copy];
        }
        public void Dispose() { }
    }

    private static NodeProto Source(long target) => new()
    {
        OpType = "BitCast", Input = { "x" }, Output = { "y" },
        Attribute = { new AttributeProto { Name = "to", Type = Attr.Int, I = target } }
    };
}
