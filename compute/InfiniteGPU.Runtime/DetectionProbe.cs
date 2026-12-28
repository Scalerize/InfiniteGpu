using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class DetectionProbe
{
    internal static TensorRegion Build(int side) => new(
        [new(ScalarType.Float32, [side, 5, 4]), new(ScalarType.Float32, [side, 3, 5])],
        [new(new TopDetection(false, .5f, .25f), [0, 1])], [2], 1 << 20);

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        byte[][] data = [new byte[program.Values[0].Bytes], new byte[program.Values[1].Bytes]];
        var boxes = MemoryMarshal.Cast<byte, float>(data[0]);
        for (int i = 0; i < boxes.Length; i += 4)
        {
            int index = i / 4 % 5;
            boxes[i] = index;
            boxes[i + 1] = 2 * index;
            boxes[i + 2] = index + 3;
            boxes[i + 3] = 2 * index + 3;
        }
        var scores = MemoryMarshal.Cast<byte, float>(data[1]);
        var expected = new byte[program.Values[^1].Bytes];
        var output = MemoryMarshal.Cast<byte, long>(expected);
        for (int row = 0; row < scores.Length / 5; ++row)
        {
            int winner = (int)((uint)(seed + 3 * row) % 5);
            for (int i = 0; i < 5; ++i) scores[row * 5 + i] = i == winner ? .875f : (i + 1) / 8f;
            output[3 * row] = row / 3;
            output[3 * row + 1] = row % 3;
            output[3 * row + 2] = winner;
        }
        return (data, expected);
    }
}
