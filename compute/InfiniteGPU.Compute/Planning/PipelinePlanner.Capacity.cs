namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Dense decoder blocks have uniform geometry. Only the two endpoints have additional
    // requirements (embeddings, final head, normalization and optional token spool).
    // For given endpoints, the sum of the k largest remaining middle capacities is
    // therefore a complete feasibility test. No search over subsets or permutations.
    private sealed class RoleCapacities
    {
        private readonly record struct Capacity(WorkerOffer Worker, int First, int Middle, int Last);
        private readonly Capacity[] _sorted;
        private readonly Dictionary<string, int> _ranks;
        private readonly long[] _prefix;
        private readonly int _last;
        public int First { get; }
        public int Middle => _sorted[0].Middle;
        private readonly int _positive;
        private readonly int _layers;
        private readonly int _warm;
        private readonly bool _hasPartial;

        public RoleCapacities(TransformerShape model, Workload job, IReadOnlyList<WorkerOffer> offers)
        {
            _layers = model.Layers;
            _sorted = offers.Select(o => new Capacity(o, Count(o, true, false), Count(o, false, false), Count(o, false, true)))
                .OrderByDescending(c => c.Middle).ToArray();
            _prefix = new long[_sorted.Length + 1];
            _ranks = new(offers.Count, StringComparer.Ordinal);
            for (var i = 0; i < _sorted.Length; i++)
            {
                _ranks.Add(_sorted[i].Worker.Id, i);
                _prefix[i + 1] = _prefix[i] + _sorted[i].Middle;
                First = Math.Max(First, _sorted[i].First);
                _last = Math.Max(_last, _sorted[i].Last);
                if (_sorted[i].Middle > 0) _positive++;
                if (_sorted[i].Worker.Cached || _sorted[i].Worker.CachedRange != null) _warm++;
                if (!_sorted[i].Worker.Cached && _sorted[i].Worker.CachedRange != null) _hasPartial = true;
            }

            int Count(WorkerOffer offer, bool first, bool last) =>
                LayerCapacity(model, job, offer.MemoryBytes, offer.CacheLimitBytes, first, last);
        }

        // Optimistic because the largest roles might need the same PC. Passing the
        // bound never guarantees feasibility. Failing it rules out every ordering.
        public int MinimumStages()
        {
            if (First == 0 || _last == 0) return int.MaxValue;
            for (int i = 0; i <= _positive; i++)
                if (_prefix[i] + First + _last >= _layers) return i + 2;
            return int.MaxValue;
        }

        public int EarliestEnd(int remaining) =>
            (int)Math.Max(1L, _layers - _last - _prefix[remaining - 1]);

        public int Available(WorkerOffer worker, bool first, bool last)
        {
            ref readonly var role = ref _sorted[_ranks[worker.Id]];
            return first ? role.First : last ? role.Last : role.Middle;
        }

        // A start-sorted prefix can contain multiple replicas of the same block.
        // Grow a contiguous cover from each end, reserving at least one layer per
        // remaining role. Both proposals still compete on the ordinary timing model.
        public bool TryWarmCover(Span<WorkerOffer> group, bool reverse)
        {
            if (!_hasPartial || _warm < group.Length) return false;
            Span<bool> used = stackalloc bool[_sorted.Length];
            used.Clear();
            int cursor = reverse ? _layers : 0;
            for (int step = 0; step < group.Length; step++)
            {
                int slot = reverse ? group.Length - step - 1 : step;
                int remaining = group.Length - step - 1;
                int available = (reverse ? cursor : _layers - cursor) - remaining;
                int best = -1, reach = 0, surplus = int.MaxValue;
                for (int i = 0; i < _sorted.Length; i++)
                {
                    if (used[i]) continue;
                    ref readonly var role = ref _sorted[i];
                    var worker = role.Worker;
                    if (!worker.Cached && worker.CachedRange is null) continue;
                    int from = worker.Cached ? 0 : worker.CachedRange!.Value.Start;
                    int to = worker.Cached ? _layers : worker.CachedRange!.Value.End;
                    if (reverse ? cursor > to : cursor < from) continue;
                    int covered = reverse ? cursor - from : to - cursor;
                    int capacity = slot == 0 ? role.First : slot == group.Length - 1 ? role.Last : role.Middle;
                    int count = Math.Min(covered, Math.Min(available, capacity));
                    if (count < 1 || count < reach) continue;
                    // Keep a longer replica free when a shorter one already covers this role.
                    if (count == reach && (covered > surplus || covered == surplus &&
                        worker.LinkBytesPerSecond <= _sorted[best].Worker.LinkBytesPerSecond)) continue;
                    best = i;
                    reach = count;
                    surplus = covered;
                }
                if (best < 0) return false;
                group[slot] = _sorted[best].Worker;
                used[best] = true;
                cursor += reverse ? -reach : reach;
            }
            return cursor == (reverse ? 0 : _layers);
        }

        public WorkerOffer[]? Select(WorkerOffer[] ordering, int stages)
        {
            int middleCount = stages - 2;
            if (middleCount > _positive) return null;
            Span<int> ranks = stackalloc int[ordering.Length];
            Span<int> middle = stackalloc int[middleCount];
            for (int i = 0; i < ranks.Length; i++) ranks[i] = _ranks[ordering[i].Id];

            foreach (int first in ranks)
            {
                if (_sorted[first].First == 0) continue;
                foreach (int last in ranks)
                {
                    if (last == first || _sorted[last].Last == 0) continue;
                    int smaller = Math.Min(first, last), larger = Math.Max(first, last);
                    int length = middleCount;
                    long sum = (long)_sorted[first].First + _sorted[last].Last;
                    if (smaller < length) { length++; sum -= _sorted[smaller].Middle; }
                    if (larger < length) { length++; sum -= _sorted[larger].Middle; }
                    if (length > _positive) continue;
                    long spare = sum + _prefix[length] - _layers;
                    if (spare < 0) continue;

                    var result = new WorkerOffer[stages];
                    result[0] = _sorted[first].Worker;
                    result[^1] = _sorted[last].Worker;
                    if (middleCount == 0) return result;
                    for (int dst = 0, i = 0; dst < middle.Length; i++)
                        if (i != first && i != last) middle[dst++] = i;

                    // Prefer earlier machines in the latency/throughput/cache order whenever
                    // the still unassigned layers fit. Unselected entries stay capacity-sorted.
                    int filled = 0;
                    foreach (int index in ranks)
                    {
                        if (index == first || index == last || _sorted[index].Middle == 0) continue;
                        int position = middle.IndexOf(index);
                        if (position < 0)
                        {
                            long remaining = spare - _sorted[middle[^1]].Middle + _sorted[index].Middle;
                            if (remaining < 0) continue;
                            spare = remaining;
                            position = middle.Length - 1;
                        }
                        result[++filled] = _sorted[index].Worker;
                        middle[(position + 1)..].CopyTo(middle[position..]);
                        middle = middle[..^1];
                        if (middle.IsEmpty) break;
                    }
                    return result;
                }
            }
            return null;
        }
    }
}
