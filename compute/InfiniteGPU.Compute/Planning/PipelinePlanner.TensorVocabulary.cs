namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private sealed partial class TensorPlacement
    {
        // A feed-forward channel occupies one row in each projection. Express the two
        // axes in equivalent rows to bound their joint capacity before either is frozen.
        private long JointLimit(TensorSlice head, WorkerOffer worker, long goal)
        {
            long neurons = NeuronLimit(head, worker);
            if (neurons == 0) return 0;
            var (memory, disk) = Minimum(head);
            long scale = Projections * model.Layers;
            long first = scale * head.Neurons + _storage.Alignment.Tokens;
            long upper = Math.Min(goal, scale * neurons * head.Neurons + model.Vocabulary);
            if (PerNeuron > 0)
            {
                long resident = Math.Min(PerNeuron / scale, (long)model.Width * job.WeightBytes);
                if (resident > 0) upper = Math.Min(upper, first + (worker.MemoryBytes - memory) / resident);
            }
            if (!model.Tied || head.Index > 0)
            {
                double cost = Math.Min(_storage.NeuronBytes / scale, _storage.TokenBytes);
                if (cost > 0) upper = Math.Min(upper, first + (long)Math.Min(goal, (worker.CacheLimitBytes - disk) / cost));
            }
            return upper;
        }

        private void FitJoint(WorkerOffer[] workers, HeadGrid grid, ReadOnlySpan<int> heads, ReadOnlySpan<double> rates)
        {
            int n = workers.Length, groups = model.Expansion / grid.NeuronStep;
            int rowStep = _storage.Alignment.Tokens, vocabulary = model.Vocabulary / rowStep;
            var slices = new TensorSlice[n];
            Span<int> limits = stackalloc int[n];
            Span<int> neurons = stackalloc int[n];
            Span<int> rows = stackalloc int[n];
            Span<int> capacities = stackalloc int[n];
            int head = 0;
            long available = 0;
            for (int i = 0; i < n; ++i)
            {
                slices[i] = heads[i] == 0 ? ProbeHeads(grid, i, n, 0) : grid.Slice(i, n, 0, head, heads[i]);
                head += heads[i];
                limits[i] = NeuronLimit(slices[i], workers[i]);
                if (limits[i] <= 0) return;
                available += limits[i];
            }
            if (available < groups) return;
            if (FitSaturated(workers, slices, limits, groups, vocabulary)) return;
            Allocate(groups, rates, limits, neurons);
            long covered = 0;
            for (int i = 0; i < n; ++i)
            {
                capacities[i] = Capacity(i, neurons[i]);
                covered += capacities[i];
            }

            // Exchange aligned groups between the rank that recovers the most vocabulary
            // rows and the one that loses the fewest. Large moves first keep the work
            // logarithmic in the size of the weights, down to a single quantization block.
            Span<int> released = stackalloc int[n];
            Span<int> accepted = stackalloc int[n];
            for (int step = groups / 2; step > 0 && covered < vocabulary; step /= 2)
            {
                ct.ThrowIfCancellationRequested();
                while (covered < vocabulary && _remaining > 0)
                {
                    int from = -1, to = -1, gain = 0;
                    for (int i = 0; i < n; ++i)
                    {
                        released[i] = neurons[i] > step ? Capacity(i, neurons[i] - step) - capacities[i] : -1;
                        accepted[i] = neurons[i] <= limits[i] - step ? capacities[i] - Capacity(i, neurons[i] + step) : -1;
                    }
                    for (int i = 0; i < n; ++i)
                    for (int j = 0; j < n; ++j)
                    {
                        if (i == j || accepted[j] < 0 || released[i] - accepted[j] <= gain) continue;
                        gain = released[i] - accepted[j];
                        from = i;
                        to = j;
                    }
                    if (gain == 0) break;
                    neurons[from] -= step;
                    neurons[to] += step;
                    capacities[from] += released[from];
                    capacities[to] -= accepted[to];
                    covered += gain;
                }
            }
            if (covered < vocabulary) return;
            Allocate(vocabulary, rates, capacities, rows);
            int first = 0, token = 0;
            for (int i = 0; i < n; ++i)
            {
                slices[i] = slices[i] with { FirstNeuron = first, Neurons = neurons[i] * grid.NeuronStep,
                    FirstToken = token, TokenCount = rows[i] * rowStep };
                first += slices[i].Neurons;
                token += slices[i].TokenCount;
            }
            Score(workers, slices);

            int Capacity(int i, int units)
            {
                var part = slices[i] with { Neurons = units * grid.NeuronStep };
                int low = 1, high = vocabulary - n + 1;
                var worker = workers[i];
                while (low < high)
                {
                    if (--_remaining < 0) return low;
                    int mid = low + (int)((high - (long)low + 1) / 2);
                    var probe = ProbeRows(part, mid);
                    var range = new LayerRange(0, model.Layers) { Slice = probe };
                    if (_storage.Bytes(probe) + ScratchBytes(model, job, range) <= worker.CacheLimitBytes &&
                        Footprint(model, job, range) <= worker.MemoryBytes) low = mid;
                    else high = mid - 1;
                }
                return low;
            }
        }
    }
}
