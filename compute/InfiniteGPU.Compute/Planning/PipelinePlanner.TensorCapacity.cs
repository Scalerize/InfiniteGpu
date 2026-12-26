namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private sealed partial class TensorPlacement
    {
        // With full attention groups only the tied rows kept on the leader can
        // change the sum of archive sizes. A deficit requires at least that many
        // rows to be reused. Try fully occupied peers first, then allow slack.
        private bool TrySaturatedHeads(WorkerOffer[] workers, HeadGrid grid)
        {
            long unit = _storage.TokenGroup;
            if (unit <= 0 || _neuronDisk <= 0 || _neuronDisk % unit != 0 ||
                _neuronDisk / unit > int.MaxValue) return false;
            int n = workers.Length;
            Int128 free = 0;
            for (int i = 0; i < n; ++i)
            {
                var part = ProbeHeads(grid, i, n, i == 0 ? grid.Units - n + 1 : 1);
                free += workers[i].CacheLimitBytes - Minimum(part).Disk;
            }
            free -= (Int128)(model.Expansion / grid.NeuronStep - n) * _neuronDisk;
            free -= (Int128)(model.Vocabulary / _storage.Alignment.Tokens - n) * unit;
            int vocabulary = model.Vocabulary / _storage.Alignment.Tokens;
            if (free >= unit || free < 0 && !model.Tied || free % unit != 0 ||
                free < -(Int128)(vocabulary - n) * unit) return false;
            int reused = model.Tied ? 1 - (int)(free / unit) : 0;
            long ratio = _neuronDisk / _storage.TokenGroup;
            int groups = model.Expansion / grid.NeuronStep;
            int columns = grid.Units - n + 2;
            var bounds = new (int Low, int High)[n * columns];
            var slices = new TensorSlice[n];
            var limits = new int[n];
            // A short context can make the conversion tile more expensive than the
            // runtime. Keep BOTH ends of each feasible interval: maximizing the upper
            // bound alone may force too many intermediate channels on the other ranks.
            int until = Math.Max(0, _remaining - Math.Max(256, options.SearchSteps / 8));
            return Visit(0, 0, 0, 0);

            bool Visit(int i, int first, int lower, long upper)
            {
                if (i == n)
                    return upper >= groups && FitSaturated(workers, slices, limits, groups, vocabulary);
                int left = grid.Units - first;
                int last = left - (n - i - 1);
                for (int h = i == n - 1 ? left : 1; h <= last; ++h)
                {
                    if (--_remaining < until) return false;
                    var head = grid.Slice(i, n, 0, first, h);
                    ref var range = ref bounds[i * columns + h];
                    if (range.High == 0) range = Interval(head, workers[i], i == 0 ? reused : 0);
                    if (range.High < 0 || groups - lower < range.Low + (long)(n - i - 1)) continue;
                    slices[i] = head;
                    limits[i] = range.High;
                    if (Visit(i + 1, first + h, lower + range.Low, upper + range.High)) return true;
                }
                return false;
            }

            (int Low, int High) Interval(TensorSlice head, WorkerOffer worker, int shared)
            {
                int limit = NeuronLimit(head, worker);
                if (limit == 0) return (0, -1);
                long extra = worker.CacheLimitBytes - Minimum(head).Disk;
                if (extra % unit != 0) return (0, -1);
                long rows = 1 + ratio + extra / unit;
                if (shared > 0)
                {
                    if (extra % _neuronDisk != 0 || extra / _neuronDisk >= limit) return (0, -1);
                    rows += shared - 1;
                }
                return SaturatedInterval(worker, head, rows, ratio, limit, vocabulary,
                    shared > 0 ? limit : 0, out int lo, out int hi) ? (lo, hi) : (0, -1);
            }
        }

        // When the whole cache is needed, every provider has a fixed number of rows
        // divided between the MLP and the output projection. Solve the resulting
        // one-dimensional bounds directly, without enumerating vocabulary entries.
        private bool FitSaturated(WorkerOffer[] workers, TensorSlice[] slices, ReadOnlySpan<int> limits,
            int groups, int vocabulary)
        {
            long unit = _storage.TokenGroup;
            if (unit <= 0 || _neuronDisk <= 0 || _neuronDisk % unit != 0) return false;
            long ratio = _neuronDisk / unit;
            if (ratio > int.MaxValue) return false;
            long needed = groups * ratio + vocabulary;
            int count = slices.Length;
            Span<long> rows = stackalloc long[count];
            Span<int> lower = stackalloc int[count];
            Span<int> upper = stackalloc int[count];
            int tied = 0;
            for (int i = 0; i < count; ++i)
            {
                var (_, disk) = Minimum(slices[i]);
                long extra = workers[i].CacheLimitBytes - disk;
                if (extra < 0 || extra / unit > needed) return false;
                if (i == 0 && model.Tied)
                {
                    // The initial embedding is already present. Output rows do not need a second copy.
                    tied = (int)Math.Min(limits[i], 1 + extra / _neuronDisk);
                    rows[i] = tied * ratio;
                }
                else rows[i] = 1 + ratio + extra / unit;
                needed -= rows[i];
                if (needed < 0) return false;
            }
            if (model.Tied)
            {
                if (needed < 1 || needed > vocabulary - count + 1) return false;
                rows[0] += needed;
            }
            else if (needed != 0) return false;

            int remaining = groups;
            long possible = 0;
            for (int i = 0; i < count; ++i)
            {
                if (!SaturatedInterval(workers[i], slices[i], rows[i], ratio, limits[i], vocabulary,
                    i == 0 ? tied : 0, out int lo, out int hi)) return false;
                lower[i] = lo;
                upper[i] = hi;
                if ((remaining -= lo) < 0) return false;
                possible += hi;
            }
            if (possible < groups) return false;
            int firstNeuron = 0, firstToken = 0;
            var result = new TensorSlice[count];
            for (int i = 0; i < count; ++i)
            {
                int add = Math.Min(remaining, upper[i] - lower[i]);
                int channels = lower[i] + add;
                int tokens = checked((int)(rows[i] - channels * ratio));
                if (tokens < 1 || tokens > vocabulary - count + 1) return false;
                remaining -= add;
                result[i] = slices[i] with { FirstNeuron = firstNeuron,
                    Neurons = channels * _storage.Alignment.Neurons, FirstToken = firstToken,
                    TokenCount = tokens * _storage.Alignment.Tokens };
                firstNeuron += result[i].Neurons;
                firstToken += result[i].TokenCount;
            }
            Score(workers, result);
            return _best != null;
        }

        private bool SaturatedInterval(WorkerOffer worker, TensorSlice basis, long rows, long ratio, int limit,
            int vocabulary, int tied, out int low, out int high)
        {
            long first = Math.Max(1L, (rows - (vocabulary - basis.Count + 1) + ratio - 1) / ratio);
            long last = Math.Min(limit, (rows - 1) / ratio);
            if (first > last) { low = high = 0; return false; }
            low = (int)first;
            high = (int)last;
            if (tied > 0) low = high = tied;
            var left = Memory(low);
            if (low == high) return left.Peak <= worker.MemoryBytes;
            var right = Memory(high);
            if (Math.Max(left.Peak, right.Peak) <= worker.MemoryBytes) return true;
            // Execution workspace increases with one axis and decreases with the other.
            // The conversion tile is smallest where their two widths meet.
            int mid = (int)Math.Clamp(Math.Ceiling(rows / (ratio +
                _storage.Alignment.Neurons / (double)_storage.Alignment.Tokens)), low, high);
            if (left.Peak <= worker.MemoryBytes) mid = low;
            else if (right.Peak <= worker.MemoryBytes) mid = high;
            else if (Memory(mid).Peak > worker.MemoryBytes)
            {
                bool start = left.Live <= worker.MemoryBytes;
                if (!start && right.Live > worker.MemoryBytes) return false;
                mid = Edge(start ? low : high, start ? high : low, true);
                if (Memory(mid).Peak > worker.MemoryBytes) return false;
            }
            low = Edge(mid, low, false);
            high = Edge(mid, high, false);
            return true;

            int Edge(int fits, int limit, bool live)
            {
                while (limit != fits)
                {
                    int test = limit + (fits - limit) / 2;
                    var value = Memory(test);
                    if ((live ? value.Live : value.Peak) <= worker.MemoryBytes) fits = test;
                    else limit = test + Math.Sign(fits - test);
                }
                return fits;
            }

            (long Peak, long Live) Memory(int count)
            {
                if (--_remaining < 0) return (long.MaxValue, long.MaxValue);
                var part = ProbeRows(basis, checked((int)(rows - ratio * count))) with
                    { Neurons = count * _storage.Alignment.Neurons };
                long peak = Footprint(model, job, new(0, model.Layers) { Slice = part }, 0, out _, out long live);
                return (peak, live);
            }
        }
    }
}
