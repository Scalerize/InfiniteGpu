using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Exercise the actual ROI kernel with a planar ramp whose sampled values are known analytically.</summary>
internal readonly record struct RoiProbe(bool HalfPixel, bool Maximum, bool Adaptive)
{
    internal static RoiProbe Of(RoiPooling roi) =>
        roi.Interpolated ? new(roi.HalfPixel, roi.Maximum, roi.SamplingRatio == 0) : default;

    internal static IEnumerable<RoiProbe> Cases(OperationKind kind)
    {
        if (kind == OperationKind.MaxRoiPool)
        {
            yield return default;
            yield break;
        }
        foreach (bool halfPixel in new[] { true, false })
            foreach (bool maximum in new[] { false, true })
                foreach (bool adaptive in new[] { false, true })
                    yield return new(halfPixel, maximum, adaptive);
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        var image = new TensorSpec(ScalarType.Float32, [2, 2, 5, 6]);
        if (kind == OperationKind.MaxRoiPool)
            return new([image, new(ScalarType.Float32, [side, 5])],
                [new(RoiPooling.Max(2, 2, .5f), [0, 1])], [2], 1 << 20);
        var op = RoiPooling.Align(2, 2, .5f, Adaptive ? 0 : 2, HalfPixel, Maximum);
        return new([image, new(ScalarType.Float32, [side, 4]), new(ScalarType.Int64, [side])],
            [new(op, [0, 1, 2])], [3], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (RoiPooling)program.Steps[0].Operation;
        int boxes = (int)program.Values[1].Dimensions[0];
        float Plane(int batch, int channel, float y, float x) =>
            1 + (seed & 7) + 8 * batch + 4 * channel + .5f * y + .125f * x;
        byte[][] inputs = program.Values.Take(program.InputCount).Select(v => new byte[v.Bytes]).ToArray();
        var image = MemoryMarshal.Cast<byte, float>(inputs[0]);
        for (int i = 0; i < image.Length; ++i)
            image[i] = Plane(i / 60, i / 30 % 2, i / 6 % 5, i % 6);

        var coordinates = MemoryMarshal.Cast<byte, float>(inputs[1]);
        var expected = new byte[program.Values[^1].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(expected);
        int next = 0;
        for (int row = 0; row < boxes; ++row)
        {
            int batch = (row ^ seed) & 1;
            int left = (row ^ (seed >> 1)) & 1;
            if (op.Interpolated) MemoryMarshal.Cast<byte, long>(inputs[2])[row] = batch;
            else coordinates[next++] = batch;
            coordinates[next++] = 2 * left;
            coordinates[next++] = 0;
            coordinates[next++] = 2 * left + (op.Interpolated ? 8 : 6);
            coordinates[next++] = op.Interpolated ? 8 : 6;

            // Each bin covers two pixels per axis. The average of a plane lies at its center.
            // Max-mode ROIAlign takes the largest weighted corner. At half-integers all weights are 1/4.
            float position = !op.Interpolated ? 1 :
                (op.Maximum ? 2 : 1) * (op.HalfPixel ? .5f : 1);
            float weight = op.Interpolated && op.Maximum && !op.HalfPixel ? .25f : 1;
            for (int i = 0; i < 8; ++i)
                output[row * 8 + i] = weight * Plane(batch, i / 4, i / 2 % 2 * 2 + position, left + i % 2 * 2 + position);
        }
        return (inputs, expected);
    }
}
