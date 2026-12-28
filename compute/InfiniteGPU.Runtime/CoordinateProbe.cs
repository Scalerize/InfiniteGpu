using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Exercise the coordinate packing and negative-index paths without user inputs.</summary>
internal static class CoordinateProbe
{
    internal static TensorRegion Build(IndexedOperation operation, int side)
    {
        long[] shape = Enumerable.Repeat(1L, operation.CoordinateColumns).ToArray();
        shape[0] = side;
        var inputs = new List<TensorSpec> { new(ScalarType.Float32, shape) };
        inputs.AddRange(Enumerable.Repeat(new TensorSpec(ScalarType.Int64, [side]), operation.CoordinateColumns));
        if (operation.Kind == OperationKind.ScatterND) inputs.Add(new(ScalarType.Float32, [side]));
        return new(inputs, [new(operation, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(IndexedOperation operation, TensorRegion region, int seed)
    {
        var inputs = region.Values.Take(region.InputCount).Select(spec => new byte[spec.Bytes]).ToArray();
        var output = new byte[region.Values[^1].Bytes];
        var expected = MemoryMarshal.Cast<byte, float>(output);
        var source = MemoryMarshal.Cast<byte, float>(inputs[0]);
        var rows = MemoryMarshal.Cast<byte, long>(inputs[1]);
        var updates = operation.Kind == OperationKind.ScatterND ? MemoryMarshal.Cast<byte, float>(inputs[^1]) : default;
        for (int i = 0; i < rows.Length; ++i)
        {
            rows[i] = -1L - i;
            source[i] = (seed & 7) + i;
            if (!updates.IsEmpty) updates[i] = -3f * i;
        }
        for (int i = 0; i < rows.Length; ++i)
        {
            int reverse = rows.Length - 1 - i;
            // Overwrite preserves the update's sign bit, including negative zero.
            expected[i] = updates.IsEmpty ? source[reverse] :
                operation.Reduction == ScatterReduction.Add ? source[i] + updates[reverse] : updates[reverse];
        }
        return (inputs, output);
    }
}
