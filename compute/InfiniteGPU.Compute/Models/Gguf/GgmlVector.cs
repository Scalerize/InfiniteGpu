using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

/// <summary>One token uses each coefficient once. Decode into registers and reuse four independent
/// partial sums over the row. More than one token stays on the tiled matrix-matrix path.</summary>
internal static partial class GgmlVector
{
    internal static bool Supports(GgmlType type) => Avx2.IsSupported && Fma.IsSupported &&
        type is GgmlType.Q4_0 or GgmlType.Q4_1 or GgmlType.Q5_0 or GgmlType.Q5_1 or GgmlType.Q8_0 or GgmlType.Q8_1
            or GgmlType.Q2_K or GgmlType.Q3_K or GgmlType.Q4_K or GgmlType.Q5_K or GgmlType.Q6_K or GgmlType.Q8_K
            or GgmlType.MxFp4 or GgmlType.NvFp4 or GgmlType.IQ4_NL or GgmlType.IQ4_XS
            or GgmlType.IQ1_S or GgmlType.IQ1_M or GgmlType.IQ2_XXS or GgmlType.IQ2_XS
            or GgmlType.IQ2_S or GgmlType.IQ3_XXS or GgmlType.IQ3_S
            or GgmlType.Q1_0 or GgmlType.Q2_0 or GgmlType.TQ1_0 or GgmlType.PTQ1_0 or GgmlType.TQ2_0;

    internal static void Multiply(GgmlType type, ReadOnlySpan<byte> packed, ReadOnlySpan<float> input, Span<float> output)
    {
        var block = GgmlBlock.For(type);
        int stride = checked((int)block.RowBytes(input.Length));
        if (packed.Length != (long)output.Length * stride) throw GgufHeader.Invalid();
        if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported)
        {
            for (int i = 0; i < output.Length; i++)
            {
                var sum = new WideDot(input);
                Process(type, packed.Slice(i * stride, stride), ref sum);
                output[i] = sum.Sum();
            }
            return;
        }
        for (int i = 0; i < output.Length; i++)
        {
            var sum = new Dot(input);
            Process(type, packed.Slice(i * stride, stride), ref sum);
            output[i] = sum.Sum();
        }
    }

    internal static void Unpack(GgmlType type, ReadOnlySpan<byte> packed, Span<float> output)
    {
        if (packed.Length != GgmlBlock.For(type).RowBytes(output.Length)) throw GgufHeader.Invalid();
        var rows = new Rows(output);
        Process(type, packed, ref rows);
    }

    private static void Process<T>(GgmlType type, ReadOnlySpan<byte> packed, ref T sink) where T : IGroups, allows ref struct
    {
        switch (type)
        {
            case GgmlType.Q2_K or GgmlType.Q3_K: SmallK(packed, ref sink, type == GgmlType.Q3_K); break;
            case GgmlType.Q4_K or GgmlType.Q5_K: MediumK(packed, ref sink, type == GgmlType.Q5_K); break;
            case GgmlType.Q6_K: Six(packed, ref sink); break;
            case GgmlType.Q8_K: EightK(packed, ref sink); break;
            case GgmlType.IQ1_S or GgmlType.IQ1_M or GgmlType.IQ2_XXS or GgmlType.IQ2_XS
                or GgmlType.IQ2_S or GgmlType.IQ3_XXS or GgmlType.IQ3_S:
                Importance(type, packed, ref sink);
                break;
            case GgmlType.IQ4_XS or GgmlType.IQ4_NL: Nonlinear(packed, ref sink, type == GgmlType.IQ4_XS); break;
            case GgmlType.Q1_0: Binary(packed, ref sink); break;
            case GgmlType.Q2_0: Pairs(packed, ref sink); break;
            case GgmlType.TQ1_0 or GgmlType.PTQ1_0: TritPlanes(packed, ref sink, type == GgmlType.PTQ1_0); break;
            case GgmlType.TQ2_0: TwoBitPlanes(packed, ref sink); break;
            case GgmlType.MxFp4: MxFloatFour(packed, ref sink); break;
            case GgmlType.NvFp4: NvFloatFour(packed, ref sink); break;
            case GgmlType.Q4_0 or GgmlType.Q4_1 or GgmlType.Q5_0 or GgmlType.Q5_1 or GgmlType.Q8_0 or GgmlType.Q8_1:
                Legacy(packed, ref sink, type, GgmlBlock.For(type).Bytes);
                break;
            default: throw new NotSupportedException("No vector kernel for this GGML encoding.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Scale(ReadOnlySpan<byte> block) => GgmlQuantization.Half(block);

    // The JIT specializes each format for either a dot product or unpacking without an
    // interface call in the lane loop. No temporary array is needed by either destination.
    private interface IGroups
    {
        int Length { get; }
        void Add(Vector256<sbyte> codes, float first, float second, float lowMin, float highMin, int start);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Decode(Vector128<sbyte> codes, Vector256<float> scale, Vector256<float> min)
    {
        var values = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(codes));
        return Fma.MultiplySubtract(values, scale, min);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> DecodeWide(Vector128<sbyte> codes, float scale, float minimum)
    {
        var values = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(codes));
        return Avx512F.FusedMultiplySubtract(values, Vector512.Create(scale), Vector512.Create(minimum));
    }

    private readonly ref struct Rows(Span<float> output) : IGroups
    {
        private readonly Span<float> _output = output;
        public int Length => _output.Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Vector256<sbyte> codes, float first, float second, float lowMin, float highMin, int start)
        {
            ref float y = ref MemoryMarshal.GetReference(_output);
            if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported)
            {
                DecodeWide(codes.GetLower(), first, lowMin).StoreUnsafe(ref y, (nuint)start);
                DecodeWide(codes.GetUpper(), second, highMin).StoreUnsafe(ref y, (nuint)(start + 16));
                return;
            }
            var left = codes.GetLower();
            var right = codes.GetUpper();
            var low = Vector256.Create(first);
            var high = Vector256.Create(second);
            var a = Vector256.Create(lowMin);
            var b = Vector256.Create(highMin);
            Decode(left, low, a).StoreUnsafe(ref y, (nuint)start);
            Decode(Sse2.ShiftRightLogical128BitLane(left, 8), low, a).StoreUnsafe(ref y, (nuint)(start + 8));
            Decode(right, high, b).StoreUnsafe(ref y, (nuint)(start + 16));
            Decode(Sse2.ShiftRightLogical128BitLane(right, 8), high, b).StoreUnsafe(ref y, (nuint)(start + 24));
        }
    }

    private ref struct Dot(ReadOnlySpan<float> vector) : IGroups
    {
        private Vector256<float> _a, _b, _c, _d;
        private readonly ReadOnlySpan<float> _vector = vector;
        public int Length => _vector.Length;

        // Every call consumes a complete 32-element GGML group. Multiply validates the number
        // of whole groups before these loads, including on the shortest supported row.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Vector256<sbyte> codes, float first, float second, float lowMin, float highMin, int start)
        {
            var left = codes.GetLower();
            var right = codes.GetUpper();
            var low = Vector256.Create(first);
            var high = Vector256.Create(second);
            var a = Vector256.Create(lowMin);
            var b = Vector256.Create(highMin);
            ref float x = ref MemoryMarshal.GetReference(_vector);
            _a = Fma.MultiplyAdd(Decode(left, low, a), Vector256.LoadUnsafe(ref x, (nuint)start), _a);
            _b = Fma.MultiplyAdd(Decode(Sse2.ShiftRightLogical128BitLane(left, 8), low, a),
                Vector256.LoadUnsafe(ref x, (nuint)(start + 8)), _b);
            _c = Fma.MultiplyAdd(Decode(right, high, b), Vector256.LoadUnsafe(ref x, (nuint)(start + 16)), _c);
            _d = Fma.MultiplyAdd(Decode(Sse2.ShiftRightLogical128BitLane(right, 8), high, b),
                Vector256.LoadUnsafe(ref x, (nuint)(start + 24)), _d);
        }

        internal readonly float Sum() => Vector256.Sum((_a + _b) + (_c + _d));
    }

    private ref struct WideDot(ReadOnlySpan<float> input) : IGroups
    {
        private readonly ReadOnlySpan<float> _input = input;
        private Vector512<float> _a, _b;
        public int Length => _input.Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Vector256<sbyte> codes, float first, float second, float lowMin, float highMin, int start)
        {
            ref float x = ref MemoryMarshal.GetReference(_input);
            _a = Avx512F.FusedMultiplyAdd(DecodeWide(codes.GetLower(), first, lowMin),
                Vector512.LoadUnsafe(ref x, (nuint)start), _a);
            _b = Avx512F.FusedMultiplyAdd(DecodeWide(codes.GetUpper(), second, highMin),
                Vector512.LoadUnsafe(ref x, (nuint)(start + 16)), _b);
        }

        // Keep the same reduction tree as the AVX2 kernel.
        internal readonly float Sum() => Vector256.Sum((_a.GetLower() + _a.GetUpper()) + (_b.GetLower() + _b.GetUpper()));
    }
}
