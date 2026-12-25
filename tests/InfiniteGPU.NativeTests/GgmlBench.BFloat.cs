using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

internal static partial class GgmlBench
{
    internal static void CompareBFloat16(int rows, int columns, int repeats)
    {
        if (rows < 1 || columns < 32 || columns % 32 != 0 || repeats < 3)
            throw new ArgumentException("Expected rows, columns divisible by 32 and at least three repeats.");
        set_num_threads(1);
        using var scope = NewDisposeScope();
        var random = new Random(274);
        var decoded = empty(rows, columns, dtype: ScalarType.Float32);
        var reduced = empty(rows, columns, dtype: ScalarType.BFloat16);
        var direct = empty_like(reduced);
        foreach (var type in Enum.GetValues<GgmlType>().Where(GgmlVector.Supports))
        {
            var block = GgmlBlock.For(type);
            if (columns % block.Elements != 0) continue;
            var packed = new byte[checked((int)block.RowBytes(columns) * rows)];
            random.NextBytes(packed);
            for (int i = 0; i < packed.Length; i += block.Bytes)
                Initialize(type, packed.AsSpan(i, block.Bytes), random);

            void Convert()
            {
                GgmlVector.Unpack(type, packed, MemoryMarshal.Cast<byte, float>(decoded.bytes));
                reduced.copy_(decoded);
            }

            void Fused() => GgmlVector.UnpackBFloat16(type, packed, MemoryMarshal.Cast<byte, ushort>(direct.bytes));
            Convert();
            Fused();
            if (!direct.bytes.SequenceEqual(reduced.bytes))
                throw new ArithmeticException($"Invalid BF16 conversion for {type}.");
            double[] times = MedianMilliseconds([Convert, Fused], repeats);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                type = type.ToString(), rows, columns, repeats, wide = Vector512.IsHardwareAccelerated,
                nativeMs = times[0], fusedMs = times[1], speedup = times[0] / times[1]
            }));
        }
    }
}
