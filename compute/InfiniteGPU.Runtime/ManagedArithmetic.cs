using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Close(float left, float right, SpecialArithmetic settings)
    {
        float difference = MathF.Abs(left - right);
        return left == right || settings.EqualNaN && float.IsNaN(left) && float.IsNaN(right) ||
            float.IsFinite(difference) &&
            difference <= settings.AbsoluteTolerance + settings.RelativeTolerance * MathF.Abs(right);
    }

    internal static bool Supports(PortableOperation operation) =>
        operation is SpecialArithmetic or TensorSeries or ProbabilityLoss or CtcAlignment or Histogram or MarginObjective or
            TensorBitCast or SegmentReduction or EmbeddingRenorm or SampleTransform or DoubleArithmetic or
            FloatDecomposition or TensorRepeats or CounterRandom or SobolSequence;

    internal static TensorSpec Shape(SpecialArithmetic operation, TensorSpec[] inputs)
    {
        bool integer = operation.Kind is OperationKind.Gcd or OperationKind.Lcm;
        var type = integer ? ScalarType.Int64 : ScalarType.Float32;
        var shape = inputs[0].Dimensions.AsSpan();
        if (inputs[0].Type != type || !operation.Accepts(inputs.Length)) throw Incompatible();
        for (int i = 1; i < inputs.Length; ++i)
        {
            if (inputs[i].Type != (operation.Kind == OperationKind.Ldexp ? ScalarType.Int64 : type))
                throw Incompatible();
            if (operation.Kind is OperationKind.LogSigmoidGradient or OperationKind.LogitGradient or
                OperationKind.GammaGradient or OperationKind.DirichletGradient &&
                !inputs[0].Matches(inputs[i])) throw Incompatible();
            shape = TensorDimensions.Broadcast(shape, inputs[i].Dimensions.AsSpan()) ?? throw Incompatible();
        }
        if (operation.Kind is OperationKind.IsClose or OperationKind.SignBit) type = ScalarType.Bool;
        return new(type, shape);
    }

    private static InvalidDataException Incompatible() => new("Incompatible numerical operands.");

    internal static void Run(PortableOperation operation, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Memory<byte> result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Supports(operation) || !operation.Accepts(inputs.Length) || inputs.Length != data.Length ||
            result.Length != output.Bytes) throw Incompatible();
        for (int i = 0; i < inputs.Length; ++i)
            if (inputs[i].Bytes != data[i].Length || result.Span.Overlaps(data[i].Span)) throw Incompatible();

        if (operation is CounterRandom counter)
        {
            CounterGenerator.Run(counter, inputs, result.Span, token);
            return;
        }
        if (operation is SobolSequence sobol)
        {
            SobolKernel.Run(sobol,inputs,data,output,result.Span,token);
            return;
        }
        if (operation is FloatDecomposition component)
        {
            if (!output.Matches(ComponentsShape(component, inputs[0]))) throw Incompatible();
            Decompose(MemoryMarshal.Cast<byte, int>(data[0].Span), MemoryMarshal.Cast<byte, int>(result.Span),
                component.Exponent, token, component.Ucrt);
            return;
        }
        if (operation is TensorRepeats runs)
        {
            ExpandRuns(runs, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is DoubleArithmetic wide)
        {
            RealPower(wide, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is SampleTransform sample)
        {
            TransformWords(sample, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is SegmentReduction segment)
        {
            RunSegments(segment, inputs, data, output, result.Span, token);
            token.ThrowIfCancellationRequested();
            return;
        }
        if (operation is EmbeddingRenorm norm)
        {
            Renormalize(norm, inputs, data, output, result.Span, token);
            token.ThrowIfCancellationRequested();
            return;
        }
        if (operation is MarginObjective margin)
        {
            ClassMargin(margin, inputs, data, output, result.Span, token);
            token.ThrowIfCancellationRequested();
            return;
        }
        if (operation is TensorBitCast reinterpret)
        {
            if (!reinterpret.CanRead(inputs[0].Type) || inputs[0].IsAffineQuantized ||
                output.Type != reinterpret.Target || output.IsAffineQuantized || result.Length != data[0].Length ||
                !output.Dimensions.AsSpan().SequenceEqual(inputs[0].Dimensions.AsSpan())) throw Incompatible();
            data[0].Span.CopyTo(result.Span);
            token.ThrowIfCancellationRequested();
            return;
        }
        if (operation is CtcAlignment alignment)
        {
            Align(alignment, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is Histogram bins)
        {
            AccumulateHistogram(bins, inputs, data, output, result.Span, token);
            token.ThrowIfCancellationRequested();
            return;
        }
        if (operation is ProbabilityLoss loss)
        {
            Probability(loss, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is TensorSeries series)
        {
            Series(series, inputs, data, output, result.Span, token);
            return;
        }
        var arithmetic = (SpecialArithmetic)operation;
        if (!output.Matches(Shape(arithmetic, inputs))) throw Incompatible();
        var x = data[0].Span;
        var y = data.Length >= 2 ? data[1].Span : default;
        var a = MemoryMarshal.Cast<byte, float>(x);
        var b = MemoryMarshal.Cast<byte, float>(y);
        var extra = data.Length == 3 ? MemoryMarshal.Cast<byte, float>(data[2].Span) : default;
        var bytes = result.Span;
        var floats = MemoryMarshal.Cast<byte, float>(bytes);
        var longs = MemoryMarshal.Cast<byte, long>(bytes);
        bool integer = output.Type == ScalarType.Int64;
        int length = integer ? longs.Length : output.Type == ScalarType.Bool ? bytes.Length : floats.Length;
        bool direct = inputs[0].Dimensions.AsSpan().SequenceEqual(output.Dimensions.AsSpan()) &&
            (inputs.Length == 1 || inputs[1].Dimensions.AsSpan().SequenceEqual(output.Dimensions.AsSpan()));
        int start = 0;
        if (arithmetic.Kind == OperationKind.SignBit && Vector.IsHardwareAccelerated)
            start = SignBits(a, bytes, token);
        if (arithmetic.Kind == OperationKind.CopySign && (direct || a.Length == length && b.Length == 1))
            start = CopySign(a, b, floats, token);
        if (arithmetic.Kind == OperationKind.LogSigmoidGradient && Vector.IsHardwareAccelerated)
            start = LogSigmoidBackward(a, b, extra, floats, token);
        if (arithmetic.Kind == OperationKind.LogitGradient && direct && Vector.IsHardwareAccelerated)
            start = LogitBackward(a, b, floats, arithmetic.Epsilon, token);
        if (arithmetic.Kind == OperationKind.IsClose && (direct || a.Length == length && b.Length == 1) &&
            Vector.IsHardwareAccelerated)
            start = CloseBytes(a, b, bytes, arithmetic, token);

        for (int i = start; i < length; ++i)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            int left = direct ? i : Offset(i, inputs[0], output);
            int right = inputs.Length < 2 ? 0 : direct ? i : Offset(i, inputs[1], output);
            if (integer)
            {
                longs[i] = Divisor(arithmetic.Kind, MemoryMarshal.Cast<byte, long>(x)[left],
                    MemoryMarshal.Cast<byte, long>(y)[right]);
                continue;
            }

            float l = a[left];
            switch (arithmetic.Kind)
            {
                case OperationKind.SignBit:
                    bytes[i] = float.IsNegative(l) ? (byte)1 : (byte)0;
                    break;
                case OperationKind.IsClose:
                    bytes[i] = Close(l, b[right], arithmetic) ? (byte)1 : (byte)0;
                    break;
                case OperationKind.Ldexp:
                    long e = MemoryMarshal.Cast<byte, long>(y)[right];
                    // Multiplication by the separately rounded FP32 factor matches aten::ldexp.
                    floats[i] = l * MathF.ScaleB(1, (int)Math.Clamp(e, -151, 129));
                    break;
                default:
                    floats[i] = Evaluate(arithmetic, l, b.IsEmpty ? 0 : b[right], extra.IsEmpty ? 0 : extra[i]);
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
    }

    // Row-major broadcast without expanding either input or allocating a table of indices.
    internal static int Offset(int index, TensorSpec input, TensorSpec output)
    {
        int position = 0, stride = 1;
        var target = output.Dimensions;
        var source = input.Dimensions;
        for (int i = 1; i <= source.Length; ++i)
        {
            if (source[^i] != 1) position += index % (int)target[^i] * stride;
            index /= (int)target[^i];
            stride *= (int)source[^i];
        }
        return position;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CopySign(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> dst, CancellationToken token)
    {
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            int n = Vector512<float>.Count;
            var sign = Vector512.Create(-0f);
            for (; i <= dst.Length - n; i += n)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var x = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(a), (nuint)i);
                var y = b.Length == 1 ? Vector512.Create(b[0]) :
                    Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(b), (nuint)i);
                // Select exactly bit 31 from the sign donor, preserving even NaN payload bits.
                (x ^ ((x ^ y) & sign)).StoreUnsafe(ref MemoryMarshal.GetReference(dst), (nuint)i);
            }
        }
        if (Vector.IsHardwareAccelerated)
        {
            int n = Vector<float>.Count;
            var sign = new Vector<float>(-0f);
            for (; i <= dst.Length - n; i += n)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var y = b.Length == 1 ? new Vector<float>(b[0]) : new Vector<float>(b[i..]);
                var x = new Vector<float>(a[i..]);
                (x ^ ((x ^ y) & sign)).CopyTo(dst[i..]);
            }
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int LogSigmoidBackward(ReadOnlySpan<float> gradient, ReadOnlySpan<float> x,
        ReadOnlySpan<float> buffer, Span<float> dst, CancellationToken token)
    {
        int i = 0;
        for (; i <= dst.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            var value = new Vector<float>(x[i..]);
            var saved = new Vector<float>(buffer[i..]);
            var ratio = saved / (Vector<float>.One + saved);
            var slope = Vector.ConditionalSelect(Vector.LessThan(value, Vector<float>.Zero),
                Vector<float>.One - ratio, ratio);
            (new Vector<float>(gradient[i..]) * slope).CopyTo(dst[i..]);
        }
        return i;
    }

    private static long Divisor(OperationKind operation, long a, long b)
    {
        static ulong Magnitude(long value) => (ulong)(value < 0 ? unchecked(-value) : value);
        ulong x = Magnitude(a), y = Magnitude(b);
        while (y != 0) (x, y) = (y, x % y);
        if (x == 0 || operation == OperationKind.Gcd) return unchecked((long)x);
        return unchecked((long)Magnitude((long)(Magnitude(a) / x * Magnitude(b))));
    }
}
