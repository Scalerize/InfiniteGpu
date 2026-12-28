using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct RotationCase(bool Interleaved, bool Indexed, bool Packed, bool Partial)
{
    internal static RotationCase Of(RotaryEmbedding rotation, TensorSpec tokens) =>
        new(rotation.Interleaved, rotation.Indexed, tokens.Dimensions.Length == 3,
            rotation.Channels != 0 && rotation.Channels < tokens.Dimensions[^1] / (tokens.Dimensions.Length == 3 ? rotation.Heads!.Value : 1));

    internal static IEnumerable<RotationCase> Cases()
    {
        for (int i = 0; i < 16; i++)
            yield return new((i & 1) != 0, (i & 2) != 0, (i & 4) != 0, (i & 8) != 0);
    }

    private int Width => Partial ? 6 : 4;

    internal TensorRegion Build(int side)
    {
        var rotation = new RotaryEmbedding(Indexed, Interleaved, Partial ? 4 : 0, Packed ? 2 : null);
        TensorSpec tokens = new(ScalarType.Float32, Packed ? [1, side, 2 * Width] : [1, 2, side, Width]);
        TensorSpec table = new(ScalarType.Float32, Indexed ? [side, 2] : [1, side, 2]);
        return Indexed
            ? new([tokens, table, table, new TensorSpec(ScalarType.Int64, [1, side])],
                [new(rotation, [0, 1, 2, 3])], [4], 1 << 20)
            : new([tokens, table, table], [new(rotation, [0, 1, 2])], [3], 1 << 20);
    }

    internal (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var inputs = program.Values.Take(program.InputCount).Select(s => new byte[s.Bytes]).ToArray();
        var data = MemoryMarshal.Cast<byte, float>(inputs[0]);
        var cosine = MemoryMarshal.Cast<byte, float>(inputs[1]);
        var sine = MemoryMarshal.Cast<byte, float>(inputs[2]);
        for (int i = 0; i < data.Length; i++) data[i] = ((i * 13 + seed) % 29 - 14) * .125f;
        int sequence = cosine.Length / 2;
        for (int i = 0; i < cosine.Length; i++)
            (cosine[i], sine[i]) = ((i + seed) & 3) switch
            {
                0 => (1f, 0f), 1 => (0f, 1f), 2 => (-1f, 0f), _ => (0f, -1f)
            };
        var expected = inputs[0].ToArray();
        var values = MemoryMarshal.Cast<byte, float>(expected);
        for (int t = 0; t < sequence; t++)
        {
            int position = Indexed ? sequence - t - 1 : t;
            if (Indexed) MemoryMarshal.Cast<byte, long>(inputs[3])[t] = position;
            for (int head = 0; head < 2; head++)
            for (int pair = 0; pair < 2; pair++)
            {
                int offset = Width * (Packed ? t * 2 + head : head * sequence + t);
                int left = offset + (Interleaved ? pair * 2 : pair);
                int right = left + (Interleaved ? 1 : 2);
                // Quarter turns form an exact independent reference including untouched suffixes.
                (values[left], values[right]) = ((position * 2 + pair + seed) & 3) switch
                {
                    0 => (data[left], data[right]),
                    1 => (-data[right], data[left]),
                    2 => (-data[left], -data[right]),
                    _ => (data[right], -data[left])
                };
            }
        }
        return (inputs, expected);
    }
}
