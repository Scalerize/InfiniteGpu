namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private sealed partial class TensorPlacement
    {
        // A lower bound makes the first probe cheap. Any slack from the conversion tile is
        // resolved by the exact stage estimator, including a paged or sliding KV history.
        private long Projections => TensorSlice.ProjectionCount(model);
        private readonly long PerNeuron = job.StreamWeights || model.Gated != null || model.Hybrid != null ? 0 :
            checked((long)TensorSlice.ProjectionCount(model) * model.Width * TensorSlice.Channels(model, false)
                / model.Expansion * job.WeightBytes);

        private (long Memory, long Disk) Minimum(TensorSlice slice)
        {
            if (splitVocabulary && slice.TokenCount == 0) slice = ProbeRows(slice, 1);
            var key = (slice.Index == 0 ? slice.Count : 0, slice.Heads, slice.KeyValueHeads, slice.TokenCount);
            if (!_minimum.TryGetValue(key, out var value))
            {
                var range = new LayerRange(0, model.Layers) { Slice = slice };
                value = (Footprint(model, job, range), checked(_storage.Bytes(slice) + ScratchBytes(model, job, range)));
                _minimum.Add(key, value);
            }
            return value;
        }

        private TensorSlice ProbeRows(TensorSlice slice, int groups)
        {
            int step = _storage.Alignment.Tokens, count = groups * step;
            int start = slice.Index == 0 ? 0 : slice.Index == slice.Count - 1 ? model.Vocabulary - count : step;
            return slice with { FirstToken = start, TokenCount = count };
        }

        private bool DivideRows(ReadOnlySpan<WorkerOffer> workers, Span<TensorSlice> slices,
            ReadOnlySpan<double> rates)
        {
            int step = _storage.Alignment.Tokens, groups = model.Vocabulary / step;
            Span<int> limits = stackalloc int[workers.Length];
            Span<int> rows = stackalloc int[workers.Length];
            long available = 0;
            for (int i = 0; i < workers.Length; i++)
            {
                int low = 0, high = groups - workers.Length + 1;
                while (low < high)
                {
                    int mid = low + (int)((high - (long)low + 1) / 2);
                    var (memory, disk) = Minimum(ProbeRows(slices[i], mid));
                    if (memory <= workers[i].MemoryBytes && disk <= workers[i].CacheLimitBytes) low = mid;
                    else high = mid - 1;
                }
                if (low == 0) return false;
                limits[i] = low;
                available += low;
            }
            if (available < groups) return false;
            Allocate(groups, rates, limits, rows);
            int first = 0;
            for (int i = 0; i < slices.Length; i++)
            {
                slices[i] = slices[i] with { FirstToken = first, TokenCount = rows[i] * step };
                first += slices[i].TokenCount;
            }
            return true;
        }

        private int NeuronLimit(TensorSlice slice, WorkerOffer worker)
        {
            if (splitVocabulary && slice.TokenCount == 0) slice = ProbeRows(slice, 1);
            if (slice.Index == 0) return ProbeNeurons(slice, worker);
            var key = (worker.MemoryBytes, worker.CacheLimitBytes, slice.Heads, slice.KeyValueHeads, slice.TokenCount);
            if (_capacities.TryGetValue(key, out int limit)) return limit;
            return _capacities[key] = ProbeNeurons(slice, worker);
        }

        private int ProbeNeurons(TensorSlice slice, WorkerOffer worker)
        {
            var (memory, disk) = Minimum(slice);
            if (memory > worker.MemoryBytes || disk > worker.CacheLimitBytes) return 0;
            int step = _storage.Alignment.Neurons;
            long delta = model.Expansion / step - 1L;
            if (_neuronDisk != 0) delta = Math.Min(delta, (worker.CacheLimitBytes - disk) / _neuronDisk);
            if (PerNeuron > 0) delta = Math.Min(delta, (worker.MemoryBytes - memory) / PerNeuron / step);
            int low = 1, high = (int)delta + 1;
            if (high == 1 || Fits(high)) return high;
            long derivative = PerNeuron + (model.FeedForwardBias ? (Projections - 1) * job.WeightBytes * model.Layers : 0) +
                4L * sizeof(float) * job.ChunkTokens;
            int near = (int)Math.Min(delta, (worker.MemoryBytes - memory) / derivative / step) + 1;
            if (near != high && Fits(near)) low = near;
            else high = near - 1;
            while (low < high)
            {
                int mid = low + (int)((high - (long)low + 1) / 2);
                if (Fits(mid)) low = mid;
                else high = mid - 1;
            }
            return low;

            bool Fits(int groups) => Footprint(model, job,
                new(0, model.Layers) { Slice = slice with { Neurons = groups * step } }) <= worker.MemoryBytes;
        }

        private int HeadLimit(HeadGrid grid, int i, int n, int maximum, WorkerOffer worker)
        {
            int low = 0, high = maximum;
            while (low < high)
            {
                int mid = low + (int)((high - (long)low + 1) / 2);
                var (memory, disk) = Minimum(grid.Slice(i, n, 0, 0, mid));
                if (memory <= worker.MemoryBytes && disk <= worker.CacheLimitBytes) low = mid;
                else high = mid - 1;
            }
            return low;
        }

        private void TryGroup(ReadOnlySpan<WorkerOffer> workers)
        {
            int n = workers.Length;
            int active = Math.Min(n, TensorSlice.AttentionRanks(model, _storage.Alignment));
            var grid = HeadGrid.For(model, active, _storage.Alignment);
            // A small device can still run an FFN interval when one head or its KV history
            // would overflow its budget. Keep attention ranks contiguous at the front.
            if (active > 1)
            {
                var (memory, disk) = Minimum(grid.Slice(1, n, 0, 0, 1));
                for (int i = 1; i < active; i++)
                {
                    if (workers[i].MemoryBytes >= memory && workers[i].CacheLimitBytes >= disk) continue;
                    active = i;
                    grid = HeadGrid.For(model, active, _storage.Alignment);
                    break;
                }
            }
            Span<int> limits = stackalloc int[n];
            Span<int> units = stackalloc int[n];
            Span<int> equal = stackalloc int[n];
            Span<double> rates = stackalloc double[n];
            units.Clear();
            equal.Clear();
            for (int i = 0; i < n; i++)
            {
                var worker = workers[i];
                rates[i] = 1 / (_frames * (double)Projections * model.Width * model.Layers * job.ProjectionBytes /
                    worker.ComputeBytesPerSecond + (worker.Cached ? 0 : _storage.NeuronBytes *
                    options.BandwidthWeight / worker.LinkBytesPerSecond));
            }
            for (int b = 0; b < grid.Bands; b++)
            {
                int begin = b * active / grid.Bands, end = (b + 1) * active / grid.Bands;
                int width = end - begin;
                long available = 0;
                for (int i = begin; i < end; i++)
                {
                    var worker = workers[i];
                    int capacity = HeadLimit(grid, i, n, grid.Units - width + 1, worker);
                    if (capacity == 0) return;
                    available += capacity;
                    limits[i] = capacity;
                    equal[i] = (int)((i + 1L - begin) * grid.Units / width - (long)(i - begin) * grid.Units / width);
                }
                if (available < grid.Units) return;
                Allocate(grid.Units, rates[begin..end], limits[begin..end], units[begin..end]);
            }
            FitNeurons(workers, grid, units, rates);
            if (!units.SequenceEqual(equal)) FitNeurons(workers, grid, equal, rates);
        }

        private void FitNeurons(ReadOnlySpan<WorkerOffer> workers, HeadGrid grid, ReadOnlySpan<int> units,
            ReadOnlySpan<double> rates)
        {
            int n = workers.Length;
            Span<int> limits = stackalloc int[n];
            Span<int> neurons = stackalloc int[n];
            var slices = new TensorSlice[n];
            int head = 0;
            for (int i = 0; i < n; ++i)
            {
                slices[i] = units[i] == 0
                    ? new(i, n, model.Heads, 0, model.KeyValueHeads, 0, 0, grid.NeuronStep)
                    : grid.Slice(i, n, head / grid.Units, head % grid.Units, units[i]);
                head += units[i];
            }
            if (splitVocabulary && !DivideRows(workers, slices, rates)) return;
            long available = 0;
            for (int i = 0; i < n; ++i)
            {
                int capacity = NeuronLimit(slices[i], workers[i]);
                if (capacity == 0) return;
                limits[i] = capacity;
                available += capacity;
            }
            int groups = model.Expansion / grid.NeuronStep;
            if (available < groups) return;
            Allocate(groups, rates, limits, neurons);
            int start = 0;
            for (int i = 0; i < n; ++i)
            {
                slices[i] = slices[i] with { FirstNeuron = start, Neurons = neurons[i] * grid.NeuronStep };
                start += slices[i].Neurons;
            }
            Score(workers, slices);
        }

        // Capped proportional allocation. Remove saturated participants first, then divide the
        // remaining channels by service rate. Every selected worker receives a nonempty interval.
        private static void Allocate(int total, ReadOnlySpan<double> rates, ReadOnlySpan<int> limits, Span<int> result)
        {
            result.Fill(1);
            int remaining = total - result.Length;
            while (remaining > 0)
            {
                int last = -1;
                double sum = 0;
                for (int i = 0; i < result.Length; ++i)
                    if (result[i] < limits[i]) { sum += rates[i]; last = i; }
                if (last < 0 || !double.IsFinite(sum) || sum <= 0) throw new InvalidDataException("Invalid tensor capacity.");
                int batch = remaining;
                double accumulated = 0;
                int rounded = 0;
                for (int i = 0; i <= last; ++i)
                {
                    if (result[i] == limits[i]) continue;
                    accumulated += rates[i];
                    int target = i == last ? batch : (int)Math.Round(batch * (accumulated / sum));
                    int take = Math.Min(limits[i] - result[i], target - rounded);
                    rounded = target;
                    remaining -= take;
                    result[i] += take;
                }
            }
        }
    }
}
