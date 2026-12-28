using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class PaddingGradientProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        long[] shape = kind.SpatialRank switch
        {
            1 => [side, side],
            2 => [1, side, side],
            3 => [1, 2, side / 2, side],
            _ => throw new InvalidDataException("Invalid padding probe rank.")
        };
        var pads = Enumerable.Repeat(1L, 2 * shape.Length).ToArray();
        pads[0] = pads[shape.Length] = 0;
        var pad = new TensorPadding(pads, kind.Border);
        var op = new PaddingGradient(pad, kind.SpatialRank);
        return new([new(ScalarType.Float32, pad.OutputShape(shape)), new(ScalarType.Float32, shape)],
            [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int seed)
    {
        var op = (PaddingGradient)region.Steps[0].Operation;
        var shape = region.Values[1].Dimensions;
        bool reflect = op.Padding.Mode == BorderMode.Reflect;
        byte[][] data = [new byte[region.Values[0].Bytes], new byte[region.Values[1].Bytes]];
        var gradient = MemoryMarshal.Cast<byte, float>(data[0]);
        var result = new byte[region.Values[1].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < gradient.Length; ++i)
        {
            int index = 0, stride = 1, remaining = i;
            for (int axis = shape.Length - 1; axis > 0; --axis)
            {
                int size = (int)shape[axis];
                int cell = remaining % (size + 2);
                int source = cell == 0 ? (reflect ? 1 : 0)
                    : cell == size + 1 ? size - (reflect ? 2 : 1) : cell - 1;
                index += source * stride;
                stride *= size;
                remaining /= size + 2;
            }
            gradient[i] = ((seed + i * 7) % 31 - 15) * .125f;
            output[index + stride * remaining] += gradient[i];
        }
        return (data, result);
    }
}
