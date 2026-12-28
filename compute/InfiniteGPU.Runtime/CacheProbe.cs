using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct CacheProbe(bool Positioned, bool Circular)
{
    internal TensorRegion Build(int side)
    {
        var cache = new TensorSpec(ScalarType.Float32, [side, 5, 2]);
        var update = new TensorSpec(ScalarType.Float32, [side, 2, 2]);
        var op = new CacheUpdate(1, Positioned, Circular);
        return Positioned
            ? new([cache, update, new(ScalarType.Int64, [side])], [new(op, [0, 1, 2])], [3], 1 << 20)
            : new([cache, update], [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (CacheUpdate)program.Steps[0].Operation;
        byte[][] data = program.Values.Take(program.InputCount).Select(v => new byte[v.Bytes]).ToArray();
        var cache = MemoryMarshal.Cast<byte, float>(data[0]);
        var update = MemoryMarshal.Cast<byte, float>(data[1]);
        for (int i = 0; i < cache.Length; ++i) cache[i] = -1 - i;
        for (int i = 0; i < update.Length; ++i) update[i] = 1 + i;
        var expected = data[0].ToArray();
        var output = MemoryMarshal.Cast<byte, float>(expected);
        for (int b = 0; b < cache.Length / 10; ++b)
        {
            int start = !op.Positioned ? 0 : op.Circular ? 4 : (seed + b) & 3;
            if (op.Positioned) MemoryMarshal.Cast<byte, long>(data[2])[b] = start;
            for (int j = 0; j < 2; ++j)
                update.Slice(b * 4 + j * 2, 2).CopyTo(output[(b * 10 + (start + j) % 5 * 2)..]);
        }
        return (data, expected);
    }
}
