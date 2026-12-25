using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

public sealed partial class BlockMatrixReader
{
    // One decoder can target the final FP32 tensor, a packed BF16 transfer tile, or
    // a short batch of dot products. The JIT specializes the sink without a boxing allocation.
    private interface IGroups
    {
        void Add(int first, Vector512<float> values);
        void Add(int first, Vector256<float> low, Vector256<float> high);
    }

    private readonly ref struct Decoded(Span<float> output) : IGroups
    {
        private readonly Span<float> _output = output;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector512<float> values) =>
            values.StoreUnsafe(ref MemoryMarshal.GetReference(_output), (nuint)first);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector256<float> low, Vector256<float> high)
        {
            ref float y = ref MemoryMarshal.GetReference(_output);
            low.StoreUnsafe(ref y, (nuint)first);
            high.StoreUnsafe(ref y, (nuint)(first + 8));
        }
    }

    private readonly ref struct Reduced(Span<ushort> output) : IGroups
    {
        private readonly Span<ushort> _output = output;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector512<float> values)
        {
            var result = Avx512F.ConvertToVector256UInt16(BFloat16Vector.Round(values));
            result.StoreUnsafe(ref MemoryMarshal.GetReference(_output), (nuint)first);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector256<float> low, Vector256<float> high)
        {
            var result = Vector256.Narrow(BFloat16Vector.Round(low), BFloat16Vector.Round(high));
            result.StoreUnsafe(ref MemoryMarshal.GetReference(_output), (nuint)first);
        }
    }

    // Both accumulators see exactly the same products and reduction order as the
    // single-vector kernel, but each packed group is loaded and decoded only once.
    private ref struct DotPair(ReadOnlySpan<float> x, ReadOnlySpan<float> y) : IGroups
    {
        internal Dot First = new(x);
        internal Dot Second = new(y);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector512<float> values)
        {
            First.Add(first, values);
            Second.Add(first, values);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector256<float> low, Vector256<float> high)
        {
            First.Add(first, low, high);
            Second.Add(first, low, high);
        }
    }

    private ref struct Dot(ReadOnlySpan<float> input) : IGroups
    {
        private readonly ReadOnlySpan<float> _input = input;
        private Vector512<float> _wide;
        private Vector256<float> _low, _high;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector512<float> values)
        {
            var x = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(_input), (nuint)first);
            _wide = Avx512F.FusedMultiplyAdd(values, x, _wide);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector256<float> low, Vector256<float> high)
        {
            ref float x = ref MemoryMarshal.GetReference(_input);
            _low = Fma.MultiplyAdd(low, Vector256.LoadUnsafe(ref x, (nuint)first), _low);
            _high = Fma.MultiplyAdd(high, Vector256.LoadUnsafe(ref x, (nuint)(first + 8)), _high);
        }

        internal readonly float Sum() => Wide
            ? Vector256.Sum(_wide.GetLower() + _wide.GetUpper()) : Vector256.Sum(_low + _high);
    }
}
