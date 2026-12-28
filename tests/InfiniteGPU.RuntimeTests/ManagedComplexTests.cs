using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedComplexTests
{
    [Fact]
    public void ConjugatePreservesSignedZerosAndPayloadsAcrossVectorTailsAndTheWire()
    {
        int count = 4096 + 2 * Vector<ulong>.Count + 3;
        var source = new TensorSpec(ScalarType.Complex64, [count]);
        var region = new Region([source], [new(new MatrixRoutine(MatrixFunction.Conjugate), [0]),
            new(new MatrixRoutine(MatrixFunction.AsPair), [1]),
            new(new MatrixRoutine(MatrixFunction.AsComplex), [2]),
            new(new MatrixRoutine(MatrixFunction.Conjugate), [3])], [1, 4], 1 << 20);
        uint[] pattern = [0x80000000u, 0, 0x7fcab123u, 0xffc00042u, 0x7f800000u, 0xff800000u, 1, 0x80000001u];
        uint[] lanes = [.. Enumerable.Range(0, 2 * count).Select(i => pattern[i % pattern.Length])];
        byte[] buffer = MemoryMarshal.AsBytes(lanes.AsSpan()).ToArray();
        var wire = RegionModel.CompileCpu(region, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        var result = RegionRuntime.ManagedOnly.Execute(restored, [buffer], default, default).Tensors;
        var flipped = MemoryMarshal.Cast<byte, uint>(result[0]);
        for (int i = 0; i < flipped.Length; ++i)
            Assert.Equal(lanes[i] ^ ((i & 1) == 1 ? 0x80000000u : 0), flipped[i]);
        Assert.Equal(buffer, result[1]);
        Assert.Throws<OperationCanceledException>(() => ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.Conjugate),
            [source], [buffer], source, new byte[buffer.Length], new(true)));
    }

    [Fact]
    public void ComplexViewsMustHaveOneImmediateCopyAndNeverEscape()
    {
        FxTensor[] tensors = [new(FxElementType.Complex64, [2], new byte[16])];
        var view = new FxStep(FxOp.Aten, 0, Call: new("_conj", "", [0], new()));
        var copy = new FxStep(FxOp.Aten, 1, Call: new("clone", "", [1], new()));
        var plan = new FxRegion(0, 1, [view, copy], [2]);
        var binding = FxBinding.ForExecution(plan, tensors, 1024, false, default);
        Assert.IsType<MatrixResultCopy>(binding.Program.Steps[1].Operation);
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [view], [1]), tensors, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [view, copy], [1, 2]), tensors, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [view, copy, copy], [2, 3]), tensors, 1024, false, default));
    }

    [Fact]
    public void InterleavedPairsRejectInvalidShapesAndUndefinedPolarCoordinates()
    {
        var real = new TensorSpec(ScalarType.Float32, [2]);
        var pairs = new TensorSpec(ScalarType.Complex64, [2]);
        var invalid = new TensorSpec(ScalarType.Float32, [2, 3]);
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixRoutine(MatrixFunction.AsComplex), [invalid]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixRoutine(MatrixFunction.JoinComplex), [real, invalid]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixRoutine(MatrixFunction.AsPair), [real]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixRoutine(MatrixFunction.AsPair, 1), [pairs]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new MatrixRoutine(MatrixFunction.AsPair),
                [new(ScalarType.Complex64, [1, 1, 1, 1, 1, 1, 1, 1])]));
        foreach (var (radius, angle) in new[] { (-1f, 0f), (float.NaN, 0f), (1f, float.PositiveInfinity) })
        {
            var a = new byte[real.Bytes];
            var b = new byte[real.Bytes];
            BitConverter.TryWriteBytes(a.AsSpan(), radius);
            BitConverter.TryWriteBytes(b.AsSpan(), angle);
            Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.Polar),
                [real, real], [a, b], pairs, new byte[pairs.Bytes], default));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(131)]
    [InlineData(4099)]
    public void AdjacentLanesAgreeWithIndependentScalarResults(int count)
    {
        var plain = new TensorSpec(ScalarType.Float32, [count]);
        var paired = new TensorSpec(ScalarType.Complex64, [count]);
        float[] radii = [.. Enumerable.Range(0, count).Select(i => (i % 43 + 1) * .125f)];
        float[] angles = [.. Enumerable.Range(0, count).Select(i => (i % 31 - 15) * .375f)];
        byte[] left = MemoryMarshal.AsBytes(radii.AsSpan()).ToArray();
        byte[] right = MemoryMarshal.AsBytes(angles.AsSpan()).ToArray();
        var parts = new byte[paired.Bytes];
        var polar = new byte[paired.Bytes];
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.JoinComplex),
            [plain, plain], [left, right], paired, parts, default);
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.Polar),
            [plain, plain], [left, right], paired, polar, default);
        float[] One(MatrixFunction operation, byte[] input, TensorSpec output)
        {
            var data = new byte[output.Bytes];
            ManagedLinearAlgebra.Run(new MatrixRoutine(operation), [paired], [input], output, data, default);
            return MemoryMarshal.Cast<byte, float>(data).ToArray();
        }
        Assert.Equal(angles, One(MatrixFunction.ImaginaryPart, parts, plain));
        var phase = One(MatrixFunction.PhaseAngle, polar, plain);
        var half = One(MatrixFunction.RoundComplexHalf, polar, paired);
        var isReal = new byte[count];
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.IsReal),
            [paired], [parts], new(ScalarType.Bool, [count]), isReal, default);
        var pairLanes = MemoryMarshal.Cast<byte, float>(parts);
        var polarLanes = MemoryMarshal.Cast<byte, float>(polar);
        for (int i = 0; i < count; ++i)
        {
            float real = radii[i] * MathF.Cos(angles[i]);
            float imaginary = radii[i] * MathF.Sin(angles[i]);
            Assert.Equal(radii[i], pairLanes[2 * i]);
            Assert.Equal(angles[i], pairLanes[2 * i + 1]);
            Assert.InRange(MathF.Abs(real - polarLanes[2 * i]), 0, 2e-6f);
            Assert.InRange(MathF.Abs(imaginary - polarLanes[2 * i + 1]), 0, 2e-6f);
            Assert.InRange(MathF.Abs(MathF.Atan2(imaginary, real) - phase[i]), 0, 2e-6f);
            Assert.Equal((float)(Half)polarLanes[2 * i], half[2 * i]);
            Assert.Equal((float)(Half)polarLanes[2 * i + 1], half[2 * i + 1]);
            Assert.Equal(angles[i] == 0 ? 1 : 0, isReal[i]);
        }
    }

    [Fact]
    public void RoundingAndZeroTestsRetainSpecialValuesAtVectorBoundaries()
    {
        const int count = 129;
        float[] pattern = [0f, -0f, 65504f, 65519f, 65520f, -65520f, 1.00048828125f, -1.00146484375f,
            MathF.ScaleB(1, -24), -MathF.ScaleB(1, -25), float.NegativeInfinity, float.PositiveInfinity, 2, float.NaN];
        float[] input = [.. Enumerable.Range(0, 2 * count).Select(i => pattern[i % pattern.Length])];
        byte[] raw = MemoryMarshal.AsBytes(input.AsSpan()).ToArray();
        var source = new TensorSpec(ScalarType.Complex64, [count]);
        var rounded = new byte[raw.Length];
        var flags = new byte[count];
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.RoundComplexHalf), [source], [raw], source, rounded, default);
        ManagedLinearAlgebra.Run(new MatrixRoutine(MatrixFunction.IsReal),
            [source], [raw], new(ScalarType.Bool, [count]), flags, default);
        var values = MemoryMarshal.Cast<byte, float>(rounded);
        for (int i = 0; i < values.Length; ++i)
        {
            float expected = (float)(Half)input[i];
            if (float.IsNaN(expected)) Assert.True(float.IsNaN(values[i]));
            else Assert.Equal(BitConverter.SingleToUInt32Bits(expected), BitConverter.SingleToUInt32Bits(values[i]));
            if ((i & 1) != 0) Assert.Equal(input[i] == 0 ? 1 : 0, flags[i / 2]);
        }
    }

    [Theory]
    [InlineData("_cast_Half")]
    [InlineData("_cast_Byte")]
    [InlineData("_cast_Char")]
    [InlineData("_cast_Short")]
    public void NarrowingStorageCannotBeObservedOrReused(string name)
    {
        FxTensor[] input = [new(FxElementType.Float32, [2], new byte[8])];
        var cast = new FxStep(FxOp.Aten, 0, Call: new(name, "", [0], new()));
        FxStep Copy(ScalarType type) => new(FxOp.Aten, 1, Call: new("_to_copy", "", [1],
            new(new AtenType("dtype", type))));
        var wide = Copy(ScalarType.Float32);
        var binding = FxBinding.ForExecution(new(0, 1, [cast, wide], [2]), input, 1024, false, default);
        Assert.Equal(ScalarType.Float32, binding.Program.Values[2].Type);
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [cast], [1]), input, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [cast, wide], [1, 2]), input, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [cast, wide, wide], [2, 3]), input, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [cast, Copy(ScalarType.Bool)], [2]), input, 1024, false, default));
    }

    [Theory]
    [InlineData(MatrixFunction.RoundByte, -1.0, 256.0)]
    [InlineData(MatrixFunction.RoundSignedByte, -129.0, 128.0)]
    [InlineData(MatrixFunction.RoundShort, -32769.0, 32768.0)]
    [InlineData(MatrixFunction.TruncateToInt32, -2147483904.0, 2147483648.0)]
    public void IntegerConversionsCheckTheRepresentableIntervalBeforeVectorCasts(
        MatrixFunction function, double underflow, double overflow)
    {
        var operation = new MatrixRoutine(function);
        var type = new TensorSpec(ScalarType.Float32, [4099]);
        var output = RegionShapes.Infer(operation, [type]);
        var source = new float[4099];
        var destination = new byte[output.Bytes];
        void Run() => ManagedLinearAlgebra.Run(operation, [type],
            [MemoryMarshal.AsBytes(source.AsSpan()).ToArray()], output, destination, default);
        source[0] = MathF.BitIncrement((float)underflow);
        source[1] = -.5f;
        source[^1] = MathF.BitDecrement((float)overflow);
        Run();
        if (function == MatrixFunction.TruncateToInt32)
        {
            Assert.Equal(int.MinValue, BitConverter.ToInt32(destination));
            Assert.Equal(2147483520, BitConverter.ToInt32(destination, destination.Length - sizeof(int)));
        }
        else
        {
            Assert.Equal((float)(int)source[0], BitConverter.ToSingle(destination));
            Assert.Equal(0, BitConverter.ToInt32(destination, sizeof(float)));
            Assert.Equal((float)(int)source[^1], BitConverter.ToSingle(destination, destination.Length - sizeof(float)));
        }
        foreach (float invalid in new[] { (float)underflow, (float)overflow, float.NaN, float.NegativeInfinity })
        {
            source[^1] = invalid;
            Assert.Throws<InvalidDataException>(Run);
        }
    }

    [Theory]
    [InlineData("tensor")]
    [InlineData("as_tensor")]
    public void ComplexScalarRequiresTwoFiniteRealLiteralsAndNoExternalInput(string name)
    {
        FxBinding Bind(AtenArguments args)
        {
            var source = new FxStep(FxOp.Aten, -1, Call: new(name, "complex", [], args));
            return FxBinding.ForExecution(new(0, 0, [source], [0]), [], 1024, false, default);
        }
        var value = new AtenArguments(new AtenComplex("t", -2.25, 3.125));
        byte[] encoded = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);
        var binding = Bind(System.Text.Json.JsonSerializer.Deserialize<AtenArguments>(encoded)!);
        Assert.Equal(2, binding.Program.InputCount);
        Assert.Equal(ScalarType.Complex64, binding.Program.Values[2].Type);
        var result = RegionRuntime.ManagedOnly.Execute(binding.Program, binding.Data, default, default).Tensors[0];
        Assert.Equal(new[] { -2.25f, 3.125f }, MemoryMarshal.Cast<byte, float>(result).ToArray());
        Assert.Throws<InvalidDataException>(() => Bind(new(new AtenComplex("t", double.MaxValue, 0))));
        Assert.Throws<InvalidDataException>(() => Bind(new(new AtenComplex("t", 0, double.NaN))));
        Assert.Throws<InvalidDataException>(() => Bind(new(new AtenNumber("t", 3))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedChirpPlansMatchIndependentDftAcrossBatchesAndChangingAxes(bool inverse)
    {
        const int rows = 5, columns = 7, pages = 2;
        var shape = new TensorSpec(ScalarType.Complex64, [pages, rows, columns]);
        var input = new float[shape.Bytes / sizeof(float)];
        for (int i = 0; i < input.Length; ++i) input[i] = MathF.Sin(i * .176f);
        var transform = new FourierTransform(Spectrum.Full, FourierScale.None, inverse, [2, 1], [columns, rows]);
        var output = new byte[shape.Bytes];
        ManagedLinearAlgebra.Run(transform, [shape], [MemoryMarshal.AsBytes(input.AsSpan()).ToArray()], shape, output, default);
        var values = MemoryMarshal.Cast<byte, float>(output);
        for (int page = 0; page < pages; ++page)
            for (int y = 0; y < rows; ++y)
                for (int x = 0; x < columns; ++x)
                {
                    var sum = Complex.Zero;
                    for (int r = 0; r < rows; ++r)
                        for (int c = 0; c < columns; ++c)
                        {
                            int src = 2 * ((page * rows + r) * columns + c);
                            double angle = (inverse ? Math.Tau : -Math.Tau) *
                                ((double)x * c / columns + (double)y * r / rows);
                            sum += new Complex(input[src], input[src + 1]) * Complex.FromPolarCoordinates(1, angle);
                        }
                    int dst = 2 * ((page * rows + y) * columns + x);
                    Assert.InRange(Math.Abs(sum.Real - values[dst]), 0, 2e-6);
                    Assert.InRange(Math.Abs(sum.Imaginary - values[dst + 1]), 0, 2e-6);
                }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(17)]
    [InlineData(257)]
    public void NuclearNormAdmitsArbitraryAxisPairsAndAccountsForOneReusableBatch(int width)
    {
        const int batches = 3;
        var source = new TensorSpec(ScalarType.Float32, [2, batches, width]);
        var op = new NuclearNorm(-1, 0, true);
        Region Build(long budget) => new([source], [new(op, [0])], [1], budget);
        long bytes = source.Bytes + batches * sizeof(float) + 2L * width * sizeof(double);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var wire = RegionModel.CompileCpu(Build(bytes), default);
        var region = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, bytes, default);
        Assert.True(region.Values[1].Matches(new(ScalarType.Float32, [1, batches, 1])));
        float[] input = [.. Enumerable.Range(0, 2 * batches * width).Select(i => MathF.Sin(.375f * i))];
        var result = RegionRuntime.ManagedOnly.Execute(region, [MemoryMarshal.AsBytes(input.AsSpan()).ToArray()],
            default, default).Tensors[0];
        for (int batch = 0; batch < batches; ++batch)
        {
            double xx = 0, yy = 0, xy = 0;
            for (int i = 0; i < width; ++i)
            {
                double x = input[batch * width + i], y = input[(batch + batches) * width + i];
                xx += x * x;
                yy += y * y;
                xy += x * y;
            }
            // Closed form for two rows. No decomposition in the reference.
            double expected = Math.Sqrt(xx + yy + 2 * Math.Sqrt(Math.Max(0, xx * yy - xy * xy)));
            Assert.InRange(Math.Abs(BitConverter.ToSingle(result, batch * sizeof(float)) - expected), 0, 2e-6);
        }
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new NuclearNorm(0, -3, false), [source]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new NuclearNorm(-4, 1, false), [source]));
    }

    [Fact]
    public void ComplexHalfRequiresAnImmediateWideningCopy()
    {
        FxTensor[] tensors = [new(FxElementType.Complex64, [2], new byte[16])];
        var half = new FxStep(FxOp.Aten, 0, Call: new("chalf", "", [0], new()));
        var copy = new FxStep(FxOp.Aten, 1, Call: new("_to_copy", "", [1],
            new(new AtenType("dtype", ScalarType.Complex64))));
        var other = new FxStep(FxOp.Aten, 1, Call: new("_to_copy", "", [1],
            new(new AtenType("dtype", ScalarType.Float32))));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [half], [1]), tensors, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [half, other], [2]), tensors, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [half, copy], [1, 2]), tensors, 1024, false, default));
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(new(0, 1, [half, copy, copy], [2, 3]), tensors, 1024, false, default));
    }

    [Theory]
    [InlineData(4, 4, true, true)]
    [InlineData(5, 3, false, false)]
    [InlineData(10, 8, true, false)]
    public void WindowedSignalRoundTripsBatchedOverlapsAndChargesScratch(int width, int span, bool half, bool normalized)
    {
        const int length = 33;
        TensorSpec signal = new(ScalarType.Float32, [2, length]);
        TensorSpec window = new(ScalarType.Float32, [span]);
        WindowedFourier Transform(bool inverse) => new(width, 2, span, true, inverse,
            true, normalized, half, inverse ? length : null);
        Region Build(long budget) => new([signal, window],
            [new(Transform(false), [0, 1]), new(Transform(true), [2, 1])], [3], budget);
        var region = Build(1 << 20);
        var forward = new WindowedLayout(Transform(false), [signal, window]);
        var inverse = new WindowedLayout(Transform(true), [forward.Output, window]);
        long bytes = region.Values.Sum(value => (long)value.Bytes) + forward.Workspace + inverse.Workspace;
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        byte[] wire = RegionModel.CompileCpu(Build(bytes), default);
        var decoded = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, bytes, default);
        float[] input = [.. Enumerable.Range(0, length * 2).Select(i => MathF.Sin(.7f * i))];
        float[] weights = [.. Enumerable.Range(0, span).Select(i => .25f + i / (float)span)];
        var actual = RegionRuntime.ManagedOnly.Execute(decoded, [MemoryMarshal.AsBytes(input.AsSpan()).ToArray(),
            MemoryMarshal.AsBytes(weights.AsSpan()).ToArray()], default, default).Tensors[0];
        var values = MemoryMarshal.Cast<byte, float>(actual);
        for (int i = 0; i < input.Length; ++i) Assert.InRange(MathF.Abs(input[i] - values[i]), 0, 1e-5f);
    }

    [Fact]
    public void WindowedSignalRejectsInvalidEdgesAndUnreconstructableSamples()
    {
        var inverse = new WindowedFourier(4, 2, 4, true, true, false, false, true);
        TensorSpec frames = new(ScalarType.Complex64, [3, 2]);
        TensorSpec window = new(ScalarType.Float32, [4]);
        var layout = RegionShapes.Infer(inverse, [frames, window]);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(inverse,
            [frames, window], [new byte[frames.Bytes], new byte[window.Bytes]], layout, new byte[layout.Bytes], default));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(inverse, [frames]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(inverse, [new(ScalarType.Complex64, [2, 2]), window]));
        Assert.Throws<InvalidDataException>(() => new WindowedFourier(4, 5, 4, true, true, false, false, true));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new WindowedFourier(8, 2, 8, false, false, true, false, true), [window]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new WindowedFourier(int.MaxValue, 1, 1, false, false, false, false, true), [window]));
    }
}
