using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Partition only read-only projections. Normalization, biases and recurrent
/// state remain available across all passes. A matrix and all its quantization data
/// travel together, independent of the prompt or of the selected token IDs.</summary>
internal sealed partial class WeightPhasePlan
{
    internal const int Fixed = -1;
    internal const string FileName = "phase.safetensors";
    private readonly Dictionary<string, int> _parts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _matrices = new(StringComparer.Ordinal);
    internal TensorShape[] Permanent { get; }
    internal TensorShape[][] Groups { get; }
    internal long FixedBytes { get; }
    internal long LargestBytes { get; }
    internal int Part(string name) => _parts.TryGetValue(name, out int index) ? index :
        throw new InvalidDataException("The tensor is outside the assigned weight phases.");
    internal bool IsMatrix(string name) => _matrices.Contains(name);

    internal WeightPhasePlan(StageDefinition stage, long capacity)
    {
        if (!stage.Workload.PhaseWeights || !stage.Workload.StreamWeights || capacity <= 0)
            throw new InvalidDataException("Expected a streamed stage with a storage allowance.");
        var shape = stage.Config.Shape;
        int width = stage.Config.SourceWeightBytes;
        var tensors = WeightLayout.ForStage(shape, stage.Layers, stage.Workload.ReturnToEmbedding).ToArray();
        var permanent = new List<TensorShape>();
        var units = new List<Unit>();
        var granularity = Mode(shape, stage.Workload);
        foreach (var unit in Units(shape, tensors, width, granularity))
        {
            if (unit.Matrix)
            {
                _matrices.Add(tensors[unit.Start].Name);
                units.Add(unit);
                continue;
            }
            var tensor = tensors[unit.Start];
            permanent.Add(tensor);
            _parts.Add(tensor.Name, Fixed);
            FixedBytes = checked(FixedBytes + unit.Bytes);
        }
        if (FixedBytes > capacity) throw new IOException("Fixed parameters exceed the assigned storage capacity.");
        var allocation = new Allocation(capacity - FixedBytes);
        // Permanent matrices need no further downloads when decoding or replaying
        // a gradient. First try to park the largest ones, always leaving enough
        // space for the largest not yet parked. No second copy is needed.
        var ranked = units.OrderByDescending(u => u.Bytes).ToArray();
        for (int i = 0; i < ranked.Length; i++)
        {
            var unit = ranked[i];
            long next = i + 1 == ranked.Length ? 0 : ranked[i + 1].Bytes;
            if (allocation.Keep(1, unit.Bytes, next) == 0) continue;
            _matrices.Remove(tensors[unit.Start].Name);
            for (int j = unit.Start; j < unit.End; j++)
            {
                permanent.Add(tensors[j]);
                _parts.Add(tensors[j].Name, Fixed);
            }
            FixedBytes = checked(FixedBytes + unit.Bytes);
        }
        long room = allocation.Remaining;
        Permanent = permanent.ToArray();
        units.RemoveAll(u => !_matrices.Contains(tensors[u.Start].Name));
        if (!stage.Workload.Training) OrderForInference(shape, tensors, units);
        var cuts = CheckpointCuts(shape, stage.Workload, stage.Layers, units, room);
        var groups = new List<TensorShape[]>();
        var intervals = new List<(TensorShape[] Tensors, long Stride, int Rows)>();
        var members = new List<TensorShape>();
        long bytes = 0;
        for (int i = 0; i < units.Count; ++i)
        {
            var unit = units[i];
            // A row interval replaces the active archive. A group straddling
            // it would be downloaded twice during a single forward pass.
            if (members.Count > 0 && (unit.Bytes > room - bytes || cuts?[i] == true))
            {
                groups.Add(members.ToArray());
                members.Clear();
                bytes = 0;
            }
            if (unit.Bytes > room)
            {
                long stride = RowStride(unit, tensors);
                if (!stage.Workload.SliceWeightRows || stride == 0 || stride > room)
                    throw new IOException("A projection and its scales exceed the assigned storage capacity.");
                var matrix = tensors[unit.Start];
                int rows = checked((int)matrix.Dimensions[0]);
                // Every call visits the same public lease prefix, regardless of the
                // requested indices. Keep any offset before the first legal position.
                if (shape.IsPositionTable(matrix.Name)) rows -= shape.Context - stage.Workload.ContextTokens;
                if (rows <= 0 || rows > matrix.Dimensions[0]) throw new InvalidDataException("Invalid projection prefix.");
                intervals.Add((tensors[unit.Start..unit.End], stride, rows));
                LargestBytes = Math.Max(LargestBytes, Math.Min(rows, room / stride) * stride);
                continue;
            }
            for (int j = unit.Start; j < unit.End; j++)
            {
                _parts.Add(tensors[j].Name, groups.Count);
                members.Add(tensors[j]);
            }
            bytes += unit.Bytes;
            LargestBytes = Math.Max(LargestBytes, bytes);
        }
        if (members.Count > 0) groups.Add(members.ToArray());
        Groups = groups.ToArray();
        if (intervals.Count != 0) AddIntervals(intervals, room);
    }

    // At selection time the search sees runs of equally sized units. At execution
    // time we visit them one by one to retain the name of each selected tensor.
    private struct Allocation(long capacity)
    {
        public long Remaining { get; private set; } = capacity;
        private long _deferred;

        internal int Keep(int count, long bytes, long next)
        {
            // If all copies fit the next smaller unit becomes the largest outstanding
            // candidate. Otherwise keep as many as possible and reserve a copy for reloads.
            long total = checked(count * bytes);
            if (total <= Remaining - Math.Max(_deferred, next))
            {
                Remaining -= total;
                return count;
            }
            _deferred = Math.Max(bytes, _deferred);
            int keep = (int)(Math.Max(0, Remaining - _deferred) / bytes);
            Remaining -= keep * bytes;
            return keep;
        }
    }

    // In a backward pass autograd revisits only active experts. Keep a complete bank
    // together then so that its transfer history cannot reveal a private route.
    private enum Granularity { Matrices, Rows, RowsAndExperts }

    private static Granularity Mode(TransformerShape model, Workload job) =>
        !job.SliceWeightRows ? Granularity.Matrices :
        model.Experts != null && !job.Training ? Granularity.RowsAndExperts : Granularity.Rows;

    private readonly record struct Unit(int Start, int End, long Bytes, bool Matrix, bool SplitStack = false);

    private static IEnumerable<Unit> Units(TransformerShape model, TensorShape[] tensors, int width, Granularity mode)
    {
        for (int i = 0; i < tensors.Length;)
        {
            var t = tensors[i];
            int start = i++;
            // Inference can visit smaller groups in checkpoint order. Keep all
            // projections and all side tensors for a given expert in the same group.
            const string marker = ".experts.";
            int cut = model.Experts == null ? -1 : t.Name.IndexOf(marker, StringComparison.Ordinal);
            long bytes = t.StorageBytes(width);
            if (cut >= 0)
            {
                int end = cut + marker.Length;
                bool split = mode == Granularity.RowsAndExperts;
                if (split && !model.Experts!.Stacked)
                {
                    end = t.Name.IndexOf('.', end) + 1;
                    if (end == 0) throw new InvalidDataException("A numbered expert is missing its projection.");
                }
                string prefix = t.Name[..end];
                while (i < tensors.Length && tensors[i].Name.StartsWith(prefix, StringComparison.Ordinal))
                    bytes = checked(bytes + tensors[i++].StorageBytes(width));
                yield return new(start, i, bytes, true, split && model.Experts!.Stacked);
                continue;
            }
            bool matrix = t.Dimensions.Length == 2 && !t.Auxiliary && !model.IsStaticTable(t.Name) &&
                !t.Name.EndsWith(".conv1d.weight", StringComparison.Ordinal);
            if (matrix)
            {
                while (i < tensors.Length && SideTensor(t, tensors[i]))
                {
                    // A scale shared across several rows cannot be assigned to
                    // just one interval. Keep the compact grid or scalar once.
                    if (mode != Granularity.Matrices && t.Packing is { Scales: { } grid } &&
                        (grid.Rows != 1 || tensors[i].Dimensions.Length < 2)) break;
                    // In row mode the per-matrix FP4 calibration is kept once in
                    // the permanent archive. Row scales still travel with the values.
                    if (mode != Granularity.Matrices && t.Packing == null && t.StorageType == "U8" &&
                        tensors[i] is { StorageType: "F32", Dimensions.Length: <= 1 }) break;
                    bytes = checked(bytes + tensors[i++].StorageBytes(width));
                }
            }
            yield return new(start, i, bytes, matrix);
        }
    }

    private static bool SideTensor(TensorShape t, TensorShape side)
    {
        if (t.Packing != null) return side.Auxiliary;
        if (t.Encoding != null || t.StorageType is not ("U8" or "F8_E4M3")) return false;
        return side.Name == t.Name + "_scale" || side.Name == t.Name + "_scale_2" ||
            side.Name == t.Name + "_scale_inv" || t.Name.EndsWith(".weight", StringComparison.Ordinal) &&
            side.Name == t.Name[..^7] + ".input_scale";
    }
}
