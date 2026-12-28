using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Shape and value oracles for the output-sensitive operators. No application inputs are consulted.</summary>
internal static class SelectionProbe
{
    internal static bool Supports(OperationKind kind) =>
        kind is OperationKind.NonZero or OperationKind.Compress or OperationKind.Unique;

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var selection = kind.Selection ?? new DataSelection(kind.Operation);
        var inputs = new List<TensorSpec>();
        if (selection.Kind == OperationKind.NonMaxSuppression)
        {
            inputs.Add(new(ScalarType.Float32, [side, 4, 4]));
            inputs.Add(new(ScalarType.Float32, [side, 1, 4]));
            if (selection.Parameters.HasFlag(DetectionInputs.Limit)) inputs.Add(new(ScalarType.Int64, []));
            if (selection.Parameters.HasFlag(DetectionInputs.Overlap)) inputs.Add(new(ScalarType.Float32, []));
            if (selection.Parameters.HasFlag(DetectionInputs.Score)) inputs.Add(new(ScalarType.Float32, []));
        }
        else
        {
            int rank = kind.Selection == null ? 1 : kind.SelectionRank;
            long[] shape = Enumerable.Repeat(1L, rank).ToArray();
            int axis = selection.Axis ?? 0;
            if (rank != 0) shape[axis < 0 ? axis + rank : axis] = side;
            inputs.Add(new(kind.Type, shape));
            if (selection.Kind == OperationKind.Compress)
                inputs.Add(new(ScalarType.Bool, selection.View == SelectionView.MaskGrid ? shape : [side]));
        }
        return new(inputs, [new(selection, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (DataSelection)program.Steps[0].Operation;
        if (op.Kind == OperationKind.NonMaxSuppression)
            return Detections(op, (int)program.Values[0].Dimensions[0], seed);
        var input = program.Values[0];
        int n = (int)input.Dimensions.Aggregate(1L, (product, dim) => product * dim);
        int[] values = new int[n];
        if (op.Kind == OperationKind.Unique)
        {
            int groups = (n + 1) / 2;
            for (int i = 0; i < n; ++i) values[i] = groups - 1 - i / 2 + (seed & 3);
            int[] order = Enumerable.Range(0, groups).Select(i => op.Sorted ? groups - 1 - i : i).ToArray();
            byte[] expected = op.Projection switch
            {
                0 => Encode(input.Type, order.Select(index => values[2 * index])),
                1 => Encode(ScalarType.Int64, order.Select(index => index * 2)),
                2 => Encode(ScalarType.Int64, Enumerable.Range(0, n).Select(i => order[i / 2])),
                _ => Encode(ScalarType.Int64, order.Select(index => Math.Min(2, n - 2 * index)))
            };
            return ([Encode(input.Type, values)], expected);
        }

        bool Keep(int index) => (index + seed) % 3 != 0;
        var kept = Enumerable.Range(0, n).Where(Keep).ToArray();
        if (op.Kind == OperationKind.NonZero)
        {
            foreach (int i in kept) values[i] = 1;
            if (op.View == SelectionView.CoordinateColumn)
                return ([Encode(input.Type, values)], Encode(ScalarType.Int64,
                    op.Projection == 0 ? kept : new int[kept.Length]));
            var coordinates = new int[kept.Length * input.Dimensions.Length];
            if (op.View == SelectionView.CoordinateRows)
                for (int i = 0; i < kept.Length; ++i) coordinates[i * input.Dimensions.Length] = kept[i];
            else
                kept.CopyTo(coordinates, 0);
            return ([Encode(input.Type, values)], Encode(ScalarType.Int64, coordinates));
        }

        for (int i = 0; i < n; ++i) values[i] = input.Type == ScalarType.Bool ? i & 1 : i;
        var mask = new byte[program.Values[1].Bytes];
        foreach (int i in kept) mask[i] = 1;
        return ([Encode(input.Type, values), mask], Encode(input.Type, kept.Select(i => values[i])));
    }

    private static byte[] Encode(ScalarType type, IEnumerable<int> values) => type switch
    {
        ScalarType.Float32 => MemoryMarshal.AsBytes(values.Select(i => (float)i).ToArray().AsSpan()).ToArray(),
        ScalarType.Int64 => MemoryMarshal.AsBytes(values.Select(i => (long)i).ToArray().AsSpan()).ToArray(),
        ScalarType.Int32 => MemoryMarshal.AsBytes(values.ToArray().AsSpan()).ToArray(),
        _ => values.Select(i => checked((byte)i)).ToArray()
    };

    private static (byte[][] Inputs, byte[] Expected) Detections(DataSelection op, int side, int seed)
    {
        var boxes = new float[side * 16];
        var scores = new float[side * 4];
        var expected = new List<int>();
        int limit = 1 + (seed & 1);
        for (int batch = 0; batch < side; ++batch)
        for (int i = 0; i < 4; ++i)
        {
            int index = (i + seed + batch) & 3;
            int k = batch * 4 + index;
            boxes[4 * k] = 4 * index;
            boxes[4 * k + 1] = 0;
            boxes[4 * k + 2] = op.CenterBoxes ? 1 : 4 * index + 1;
            boxes[4 * k + 3] = 1;
            scores[k] = 1 - .25f * i;
            if (i < limit && op.Parameters.HasFlag(DetectionInputs.Limit))
                expected.AddRange([batch, 0, index]);
        }
        List<byte[]> inputs = [MemoryMarshal.AsBytes(boxes.AsSpan()).ToArray(), MemoryMarshal.AsBytes(scores.AsSpan()).ToArray()];
        if (op.Parameters.HasFlag(DetectionInputs.Limit)) inputs.Add(BitConverter.GetBytes((long)limit));
        if (op.Parameters.HasFlag(DetectionInputs.Overlap)) inputs.Add(BitConverter.GetBytes(.5f));
        if (op.Parameters.HasFlag(DetectionInputs.Score)) inputs.Add(BitConverter.GetBytes(.6f));
        return ([.. inputs], Encode(ScalarType.Int64, expected));
    }
}
