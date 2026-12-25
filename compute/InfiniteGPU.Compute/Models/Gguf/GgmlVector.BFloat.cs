using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlVector
{
    internal static void UnpackBFloat16(GgmlType type, ReadOnlySpan<byte> packed, Span<ushort> output)
    {
        if (packed.Length != GgmlBlock.For(type).RowBytes(output.Length)) throw GgufHeader.Invalid();
        var rows = new BFloatRows(output);
        Process(type, packed, ref rows);
    }

    private readonly ref struct BFloatRows(Span<ushort> output) : IGroups
    {
        private readonly Span<ushort> _output = output;
        public int Length => _output.Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Vector256<sbyte> codes, float first, float second, float lowMin, float highMin, int start)
        {
            ref ushort y = ref MemoryMarshal.GetReference(_output);
            var left = codes.GetLower();
            var right = codes.GetUpper();
            if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported)
            {
                var a = BFloat16Vector.Round(DecodeWide(left, first, lowMin));
                var b = BFloat16Vector.Round(DecodeWide(right, second, highMin));
                Vector512.Narrow(a, b).StoreUnsafe(ref y, (nuint)start);
                return;
            }
            Convert(left, first, lowMin).StoreUnsafe(ref y, (nuint)start);
            Convert(right, second, highMin).StoreUnsafe(ref y, (nuint)(start + 16));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ushort> Convert(Vector128<sbyte> values, float factor, float offset)
        {
            var scale = Vector256.Create(factor);
            var min = Vector256.Create(offset);
            var low = BFloat16Vector.Round(Decode(values, scale, min));
            var high = BFloat16Vector.Round(Decode(Sse2.ShiftRightLogical128BitLane(values, 8), scale, min));
            return Vector256.Narrow(low, high);
        }
    }
}
