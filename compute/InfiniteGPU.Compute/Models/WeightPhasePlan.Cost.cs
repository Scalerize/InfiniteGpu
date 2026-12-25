using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class WeightPhasePlan
{
    // A placement search evaluates the same model for many worker ranges. Store
    // scalar sizes only, without retaining its generated names or a copy of the layout.
    private static readonly ConditionalWeakTable<TransformerShape, ConcurrentDictionary<(int, bool, Granularity), CostIndex>> Costs = new();

    internal readonly record struct Cost(long Fixed, long Largest, long Metadata)
    {
        public long MinimumBytes => checked(Fixed + Largest);
    }

    internal static Cost Measure(TransformerShape model, Workload job, LayerRange layers) =>
        Index(model, job, layers).Measure(layers);

    internal readonly record struct Traffic(long Bytes, long MinimumRequests, long FragmentBytes)
    {
        internal long OmittedBytes { get; init; }
        internal static Traffic Impossible => new(long.MaxValue, long.MaxValue, long.MaxValue);
    }

    internal static Traffic Reload(TransformerShape model, Workload job, LayerRange layers, long capacity) =>
        Index(model, job, layers).Reload(layers, capacity, model.Context - job.ContextTokens);

    internal static long ReloadBytes(TransformerShape model, Workload job, LayerRange layers, long capacity) =>
        Reload(model, job, layers, capacity).Bytes;

    private static CostIndex Index(TransformerShape model, Workload job, LayerRange layers)
    {
        int width = job.SourceWeightBytes ?? job.WeightBytes;
        // A tied embedding does not need a second physical copy if both ends
        // live in this stage. Summing per-layer layouts would otherwise add one.
        bool reuse = job.ReturnToEmbedding || model.Tied && layers.Count == model.Layers;
        return Costs.GetOrCreateValue(model).GetOrAdd((width, reuse, Mode(model, job)),
            static (key, shape) => new(shape, key.Item1, key.Item2, key.Item3), model);
    }

    private sealed class CostIndex
    {
        private readonly long[] _fixed;
        private readonly long[] _metadata;
        private readonly long[] _peaks;
        private readonly int[] _offsets;
        private readonly int _layers;
        private readonly long _singleTokenBytes;
        private readonly long _sharedBytes;
        private readonly long _sharedMetadata;
        private readonly int _sharedTensors;
        private readonly (long Bytes, long Stride) _positions;
        private readonly string? _pattern;
        private readonly Sizes[] _sizes;
        internal int TensorCount(int start, int end) => checked(_sharedTensors + (_offsets[end] - _offsets[start]));

        private static long Metadata(TensorShape t) => 1024L + 8L * t.Name.Length + 32L * t.Dimensions.Length;

        // A sorted list of layer numbers per distinct matrix size uses one integer per
        // matrix. Ranges are queried without materialising a layout for each proposed cut.
        private readonly record struct Sizes(long Bytes, long Stride, int[] Layers)
        {
            internal int Count(LayerRange range) => Below(range.End) - Below(range.Start);

            private int Below(int end)
            {
                int lo = 0, hi = Layers.Length;
                while (lo < hi)
                {
                    int i = lo + ((hi - lo) >> 1);
                    if (Layers[i] < end) lo = i + 1;
                    else hi = i;
                }
                return lo;
            }
        }

        internal CostIndex(TransformerShape model, int width, bool returnToEmbedding, Granularity mode)
        {
            if (mode == Granularity.RowsAndExperts && model.Experts is { } experts)
            {
                // Accumulate in the model's original top-k order even when the file
                // visits experts in ascending order. Only one layer needs this buffer.
                _singleTokenBytes = checked((long)experts.Selected * model.Width * sizeof(float));
                _pattern = experts.Pattern;
            }
            var sizes = new Dictionary<(long Bytes, long Stride), List<int>>();
            _layers = model.Layers;
            _sharedBytes = model.SharedWeightBytes;
            _sharedTensors = _sharedBytes == 0 ? 0 : model.CrossAttention?.SharedTable != null ? 1 : RotaryWeights.Count;
            _fixed = new long[_layers + 1];
            _metadata = new long[_layers + 1];
            _peaks = new long[checked(_layers * 2)];
            _offsets = new int[_layers + 1];
            for (int i = 0; i < _layers; i++)
            {
                var tensors = WeightLayout.ForStage(model, new(i, 1), returnToEmbedding);
                // Shared tables occupy the first slots once per stage.
                if (_sharedTensors != 0 && i == 0) _sharedMetadata = tensors.Take(_sharedTensors).Sum(Metadata);
                var layout = (_sharedTensors == 0 ? tensors : tensors.Skip(_sharedTensors)).ToArray();
                _offsets[i + 1] = checked(_offsets[i] + layout.Length);
                _fixed[i + 1] = _fixed[i];
                _metadata[i + 1] = _metadata[i];
                foreach (var unit in Units(model, layout, width, mode))
                {
                    if (unit.Matrix)
                    {
                        long stride = mode != Granularity.Matrices ? RowStride(unit, layout) : 0;
                        if (i == 0 && stride > 0 && model.IsPositionTable(layout[unit.Start].Name))
                            _positions = (unit.Bytes, stride);
                        _peaks[i + _layers] = Math.Max(_peaks[i + _layers], stride > 0 ? stride : unit.Bytes);
                        var key = (unit.Bytes, stride);
                        if (!sizes.TryGetValue(key, out var indices)) sizes.Add(key, indices = []);
                        indices.Add(i);
                    }
                    else _fixed[i + 1] = checked(_fixed[i + 1] + unit.Bytes);
                }
                // Names, dimensions, phase membership and the temporary SafeTensors
                // header while replacing one group. No matrix contents are duplicated.
                foreach (var t in layout)
                    _metadata[i + 1] = checked(_metadata[i + 1] + Metadata(t));
            }
            _sizes = sizes.OrderByDescending(g => g.Key.Bytes)
                .Select(g => new Sizes(g.Key.Bytes, g.Key.Stride, g.Value.ToArray())).ToArray();
            for (int i = _layers - 1; i > 0; i--)
                _peaks[i] = Math.Max(_peaks[2 * i], _peaks[2 * i + 1]);
        }

        internal Traffic Reload(LayerRange layers, long capacity, int unusedPositions)
        {
            long fixedBytes = checked(_fixed[layers.End] - _fixed[layers.Start] + _sharedBytes);
            long room = Math.Max(0, capacity - fixedBytes);
            var allocation = new Allocation(room);
            long reload = 0, bytes = 0, intervals = 0, fragmented = 0;
            int count = 0;
            checked
            {
                foreach (var size in _sizes)
                {
                    int n = size.Count(layers);
                    if (n == 0) continue;
                    if (count != 0) reload += (count - allocation.Keep(count, bytes, size.Bytes)) * bytes;
                    (count, bytes) = (n, size.Bytes);
                    if (bytes <= room) continue;
                    // If the largest matrix exceeds the initial allowance, no matrix can
                    // be retained. The whole allowance is then used for each row interval.
                    long stride = size.Stride;
                    if (stride <= 0 || stride > room) return Traffic.Impossible;
                    long height = room / stride;
                    intervals += n * (1 + (bytes / stride - 1) / height);
                    fragmented += n * bytes;
                }
                if (count != 0) reload += (count - allocation.Keep(count, bytes, 0)) * bytes;
                long omitted = 0;
                if (layers.Start == 0 && unusedPositions > 0 && _positions.Stride > 0 && _positions.Bytes > room)
                {
                    // This matrix was counted with other equal shapes above. Adjust only
                    // its unused suffix. The index remains reusable across context sizes.
                    long height = room / _positions.Stride;
                    long rows = _positions.Bytes / _positions.Stride;
                    omitted = unusedPositions * _positions.Stride;
                    intervals -= (rows - 1) / height - (rows - unusedPositions - 1) / height;
                    fragmented -= omitted;
                    reload -= omitted;
                }
                // A lower bound for the other matrices, packed in checkpoint order.
                // Parallel ranges in the same archive pay one round trip, not one per tensor.
                long grouped = reload - fragmented;
                long waves = grouped == 0 ? 0 : 1 + (grouped - 1) / allocation.Remaining;
                return new(reload, intervals + waves, fragmented) { OmittedBytes = omitted };
            }
        }

        internal Cost Measure(LayerRange layers)
        {
            int left = layers.Start + _layers, right = layers.End + _layers;
            long peak = 0;
            while (left < right)
            {
                if ((left & 1) != 0) peak = Math.Max(peak, _peaks[left++]);
                if ((right & 1) != 0) peak = Math.Max(peak, _peaks[--right]);
                left >>= 1;
                right >>= 1;
            }
            long metadata = checked(_metadata[layers.End] - _metadata[layers.Start] + _sharedMetadata);
            if (_pattern != null && _pattern.AsSpan(layers.Start, layers.Count).Contains('e'))
                metadata = checked(metadata + _singleTokenBytes);
            return new(checked(_fixed[layers.End] - _fixed[layers.Start] + _sharedBytes), peak, metadata);
        }
    }
}
