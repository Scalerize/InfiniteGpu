using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class GradientScaleProbe
{
    internal static TensorRegion Build(GradientScaleStage stage, int side)
    {
        TensorSpec rows = new(ScalarType.Float32, [2,side]);
        TensorSpec scalar = new(ScalarType.Float32, []);
        TensorSpec[] inputs = stage switch
        {
            GradientScaleStage.Unscale => [rows,scalar],
            GradientScaleStage.Overflow => [rows,rows,scalar],
            _ => [scalar,new(ScalarType.Int32,[]),scalar]
        };
        GradientScale op = stage is GradientScaleStage.Adjust or GradientScaleStage.Counter
            ? new(stage, 2, .5f, 4) : new(stage);
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(GradientScaleStage stage, int side, int seed)
    {
        static byte[] Raw(float[] row) => MemoryMarshal.AsBytes(row.AsSpan()).ToArray();
        if (stage is GradientScaleStage.Adjust or GradientScaleStage.Counter)
            return ([Raw([16]), BitConverter.GetBytes(3), Raw([0])],
                stage == GradientScaleStage.Adjust ? Raw([32]) : BitConverter.GetBytes(0));
        float[] entries = [.. Enumerable.Range(0, side * 2).Select(i => (float)((i + seed % 13) % 13 - 6))];
        if (stage == GradientScaleStage.Unscale)
            return ([Raw(entries), Raw([.25f])], Raw([.. entries.Select(x => x / 4)]));
        var first = Raw(entries);
        entries[^1] = float.PositiveInfinity;
        return ([first,Raw(entries),Raw([0])],Raw([1]));
    }
}
