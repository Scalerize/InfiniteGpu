using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct DeformableProbe(bool Bias, bool Mask, bool Grouped, bool SplitOffsets)
{
    internal static DeformableProbe Of(DeformableConvolution op) =>
        new(op.Filter.HasBias, op.Modulated, op.Filter.Groups > 1, op.OffsetGroups > 1);

    internal static IEnumerable<DeformableProbe> Cases()
    {
        foreach (bool bias in new[] { true, false })
        foreach (bool mask in new[] { true, false })
        foreach (bool grouped in new[] { false, true })
        foreach (bool offsets in new[] { false, true })
            yield return new(bias, mask, grouped, offsets);
    }

    internal TensorRegion Build(int side)
    {
        int groups = Grouped ? 2 : 1;
        int offsetGroups = SplitOffsets ? 2 : 1;
        var filter = new Convolution(2, groups, Bias, [], [1, 0, 0, 1], []);
        var op = new DeformableConvolution(filter, offsetGroups, Mask);
        var inputs = new List<TensorSpec>
        {
            new(ScalarType.Float32, [side, 2, 4, 4]),
            new(ScalarType.Float32, [2, 2 / groups, 2, 2]),
            new(ScalarType.Float32, [side, 8 * offsetGroups, 4, 4])
        };
        if (Bias) inputs.Add(new(ScalarType.Float32, [2]));
        if (Mask) inputs.Add(new(ScalarType.Float32, [side, 4 * offsetGroups, 4, 4]));
        return new(inputs.ToArray(), [new(op, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 8 << 20);
    }

    // Direct scalar bilinear interpolation in pixel space, independent of the normalized grid.
    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (DeformableConvolution)program.Steps[0].Operation;
        byte[][] data = program.Values.Take(program.InputCount).Select(v => new byte[v.Bytes]).ToArray();
        for (int port = 0; port < data.Length; ++port)
        {
            var values = MemoryMarshal.Cast<byte, float>(data[port]);
            for (int i = 0; i < values.Length; ++i)
            {
                int code = ((i * 13 + i / 5 + seed + port) & 15) - 7;
                values[i] = port == 2 ? code / 8f : code / 16f;
            }
        }
        var image = MemoryMarshal.Cast<byte, float>(data[0]);
        var weights = MemoryMarshal.Cast<byte, float>(data[1]);
        var delta = MemoryMarshal.Cast<byte, float>(data[2]);
        var bias = op.Filter.HasBias ? MemoryMarshal.Cast<byte, float>(data[3]) : Span<float>.Empty;
        var mask = op.Modulated ? MemoryMarshal.Cast<byte, float>(data[^1]) : Span<float>.Empty;
        int inputs = (int)program.Values[1].Dimensions[1];
        var expected = new byte[program.Values[^1].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(expected);
        for (int index = 0; index < output.Length; ++index)
        {
            int b = index / 32, channel = index / 16 % 2, pixel = index % 16;
            double sum = bias.IsEmpty ? 0 : bias[channel];
            for (int local = 0; local < inputs; ++local)
            for (int tap = 0; tap < 4; ++tap)
            {
                int source = inputs == 1 ? channel : local;
                int group = source * op.OffsetGroups / 2;
                int plane = (b * op.OffsetGroups + group) * 4 + tap;
                double y = pixel / 4 - 1 + tap / 2 + delta[32 * plane + pixel];
                double x = pixel % 4 + tap % 2 + delta[32 * plane + pixel + 16];
                int top = (int)Math.Floor(y), left = (int)Math.Floor(x);
                double sample = 0;
                for (int row = top; row <= top + 1; ++row)
                for (int col = left; col <= left + 1; ++col)
                    if ((uint)row < 4 && (uint)col < 4)
                        sample += image[b * 32 + source * 16 + row * 4 + col] *
                            (1 - Math.Abs(y - row)) * (1 - Math.Abs(x - col));
                if (!mask.IsEmpty) sample *= mask[16 * plane + pixel];
                sum += sample * weights[(channel * inputs + local) * 4 + tap];
            }
            output[index] = (float)sum;
        }
        return (data, expected);
    }
}
