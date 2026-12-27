using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private sealed partial class TensorPlacement(TransformerShape model, Workload job, PlacementOptions options,
        bool splitVocabulary, CancellationToken ct, TensorStorage storageLayout)
    {
        private readonly TensorStorage _storage = storageLayout;
        // The size of an older adapter's temporary file varies with mixer
        // channels. Attention factors instead depend only on the chosen heads.
        private readonly long _neuronDisk = checked(storageLayout.Neuron +
            (job.SpoolAdapter && model.StateSpace != null
                ? AdapterLayout.MixerElements(job.AdapterRank, model.Layers, storageLayout.Alignment.Neurons) * sizeof(float)
                : 0));
        private readonly long _frames = options.Frames(job, model);
        private readonly Dictionary<(int Ranks, int Heads, int Keys, int Tokens), (long Memory, long Disk)> _minimum = [];
        private readonly Dictionary<(long Ram, long Disk, int Heads, int Keys, int Tokens), int> _capacities = [];
        private PipelinePlacement? _best;

        internal PipelinePlacement? Find(WorkerOffer[] candidates, int requested, int limit)
        {
            double Capacity(WorkerOffer w) => Math.Min(
                _storage.NeuronBytes == 0 ? double.MaxValue : w.CacheLimitBytes / _storage.NeuronBytes,
                Math.Max(0, w.MemoryBytes - job.RuntimeBytes) / (double)Math.Max(1L, PerNeuron));
            double Speed(WorkerOffer w) => 1 / (_frames * job.ProjectionBytes / w.ComputeBytesPerSecond +
                (w.Cached ? 0 : options.BandwidthWeight * (job.SourceWeightBytes ?? job.WeightBytes) / w.LinkBytesPerSecond));
            // Prune impossible cohort sizes using only mandatory bytes, before constructing
            // any per-device shapes. Do not mix the memory and disk of two PCs in admission.
            var all = new LayerRange(0, model.Layers);
            double disk = DiskBytes(model, job, all);
            double ram = AttentionLayout.For(model, all).StateBytes(model, job) +
                (double)job.LeaderTokenizerBytes + job.MediaWorkspace(model);
            if (!job.StreamWeights && model.Gated == null && model.Hybrid == null)
            {
                var full = new TensorSlice(0, 1, 0, model.Heads, 0, model.KeyValueHeads, 0, model.Expansion);
                ram += (full.LayerElements(model, false) + (double)model.EmbeddingElements) * job.WeightBytes;
            }
            int minimum = Math.Max(2, requested);
            if (options.SharedMemoryBytes > 0 && ram + minimum * (double)job.RuntimeBytes > options.SharedMemoryBytes)
                return null;
            var memory = candidates.OrderByDescending(w => w.MemoryBytes).ToArray();
            var storage = candidates.OrderByDescending(w => w.CacheLimitBytes).ToArray();
            double totalRam = 0, totalDisk = 0;
            int fit = 0;
            double repeated = _storage.Shared - _storage.AttentionShared + (splitVocabulary ? _storage.TokenShared : 0);
            while (fit < limit && (totalRam < ram || totalDisk < disk + (Math.Max(fit, minimum) - 1) * repeated))
            {
                totalRam += Math.Max(0, memory[fit].MemoryBytes - job.RuntimeBytes);
                totalDisk += storage[fit].CacheLimitBytes;
                fit++;
            }
            minimum = Math.Max(minimum, fit);
            if (totalRam < ram || totalDisk < disk + (minimum - 1) * repeated ||
                requested > 0 && requested < minimum) return null;
            var capacity = candidates.OrderByDescending(Capacity).ThenByDescending(Speed).ToArray();
            var available = new double[limit + 1];
            for (int i = 0; i < limit; i++) available[i + 1] = available[i] + Capacity(capacity[i]);
            if (available[limit] < model.Expansion) return null;
            var speed = candidates.OrderByDescending(Speed).ThenByDescending(Capacity).ToArray();
            var link = candidates.OrderByDescending(w => w.LinkBytesPerSecond).ThenBy(w => w.RoundTripSeconds).ToArray();
            int stop = requested > 0 ? requested : limit;
            var group = new WorkerOffer[limit];
            if (speed.Any(w => w.CachedTensor.HasValue)) TryCached(speed, group, requested);
            for (int n = minimum; n <= stop; ++n)
            {
                ct.ThrowIfCancellationRequested();
                if (available[n] < model.Expansion) continue;
                var grid = HeadGrid.For(model, Math.Min(n, TensorSlice.AttentionRanks(model, _storage.Alignment)),
                    _storage.Alignment);
                var minimumLead = Minimum(grid.Slice(0, n, 0, 0, 1));
                var leader = Array.Find(capacity, w => w.MemoryBytes >= minimumLead.Memory && w.CacheLimitBytes >= minimumLead.Disk);
                if (leader == null) continue;
                Consider(capacity, n, leader);
                if (!speed.AsSpan(0, n).SequenceEqual(capacity.AsSpan(0, n))) Consider(speed, n, leader);
                if (!link.AsSpan(0, n).SequenceEqual(capacity.AsSpan(0, n))) Consider(link, n, leader);
                if (_best == null) SearchHeads(capacity, n);
                // Include one larger group for throughput, keeping admission bounded on large fleets.
                if (_best != null && _best.Stages.Count <= n) stop = Math.Min(stop, n + 1);
            }
            return _best;

            void Consider(WorkerOffer[] order, int count, WorkerOffer leader)
            {
                Array.Copy(order, group, count);
                TryGroup(group.AsSpan(0, count));
                if (order[0] == leader) return;
                int other = Array.IndexOf(order, leader, 0, count);
                if (other > 0) group[other] = group[0];
                else Array.Copy(order, 0, group, 1, count - 1);
                group[0] = leader;
                TryGroup(group.AsSpan(0, count));
            }
        }

        // A second launch can reuse the previous intervals even after throughput measurements
        // have moved. Cache reports are untrusted hints. Recheck all dimensions and budgets.
        private void TryCached(WorkerOffer[] candidates, WorkerOffer[] group, int requested)
        {
            int n = 0, heads = 0, neurons = 0, tokens = 0;
            var prior = candidates.Where(c => c.CachedTensor != null)
                .OrderBy(c => c.CachedTensor!.Value.FirstNeuron);
            foreach (var worker in prior)
            {
                var hint = worker.CachedTensor!.Value;
                if (n == group.Length || hint.Leader != (n == 0) || hint.FirstHead != heads ||
                    hint.FirstNeuron != neurons || hint.Heads < 0 || hint.Heads > model.Heads - heads ||
                    (hint.TokenCount > 0) != splitVocabulary || hint.FirstToken != tokens ||
                    hint.TokenCount < 0 || hint.TokenCount > model.Vocabulary - tokens ||
                    hint.Neurons < 1 || hint.Neurons > model.Expansion - neurons) continue;
                group[n++] = worker;
                heads += hint.Heads;
                neurons += hint.Neurons;
                tokens += hint.TokenCount;
            }
            if (n < 2 || requested > 0 && n != requested || heads != model.Heads || neurons != model.Expansion ||
                splitVocabulary && tokens != model.Vocabulary) return;
            int width = model.StateSpace != null ? 1 : model.Heads / model.KeyValueHeads;
            var slices = new TensorSlice[n];
            for (int i = 0; i < n; i++)
            {
                var hint = group[i].CachedTensor!.Value;
                int key = hint.FirstHead / width;
                slices[i] = new(i, n, hint.FirstHead, hint.Heads, key, (hint.FirstHead + hint.Heads - 1) / width + 1 - key,
                    hint.FirstNeuron, hint.Neurons) { FirstToken = hint.FirstToken, TokenCount = hint.TokenCount };
                try { slices[i].Validate(model); }
                catch (InvalidDataException) { return; }
            }
            Score(group.AsSpan(0, n), slices);
        }

        private void Score(ReadOnlySpan<WorkerOffer> workers, ReadOnlySpan<TensorSlice> slices)
        {
            var stages = new StagePlacement[workers.Length];
            double load = 0, critical = 0, outbound = 0;
            long shared = 0;
            double positions = job.Training ? Math.Min(int.MaxValue, (long)options.EstimatedInputTokens * job.Frames) :
                (options.EstimatedInputTokens + (double)job.Frames - 1 +
                ContextReplay.For(model, job, options.EstimatedInputTokens, job.Frames).Positions) * options.InferenceSequences;
            var source = SourceTransfer.For(model.CrossAttention, job.ChunkTokens, options.InferenceSequences);
            double projectionCalls = splitVocabulary ? (double)job.Frames * options.InferenceSequences : 0;
            double routes = positions * TensorSlice.RouteBytes(model);
            int visits = TensorCalls.ExecutedLayers(model);
            double choices = TensorSelection.For(model)?.GenerationBytes(model, job, options.EstimatedInputTokens,
                job.Frames) * (double)options.InferenceSequences ?? 0;
            for (int i = 0; i < workers.Length; i++)
            {
                var worker = workers[i];
                var slice = slices[i];
                var range = new LayerRange(0, model.Layers) { Slice = slice };
                long memory = Footprint(model, job, range);
                if (memory > worker.MemoryBytes || DiskBytes(model, job, range) > worker.CacheLimitBytes) return;
                if (options.SharedMemoryBytes > 0 && (shared = checked(shared + memory)) > options.SharedMemoryBytes) return;
                var local = slice.Local(model);
                bool cached = worker.Cached || worker.CachedTensor?.Matches(slice) == true;
                double encoded = cached ? 0 : _storage.NetworkBytes(slice) +
                    (i == 0 ? (double)job.LeaderTokenizerFileBytes : 0);
                if (i == 0) encoded += job.LeaderMediaFileBytes;
                double cold = encoded * options.BandwidthWeight / worker.LinkBytesPerSecond;
                double head = splitVocabulary ? (double)slice.TokenCount * model.Width :
                    i != 0 ? 0 : model.Hybrid is { Feedback: not null } text
                        ? text.Layout.FeedbackElements : model.EmbeddingElements;
                double body = slice.LayerElements(local, true);
                var encodedSource = slice.Heads == 0 ? default : source;
                // Cross-attention projects the encoded keys and values once per source chunk.
                if (encodedSource.Calls > 0)
                    body += 2d * model.Width * local.KeyValueWidth * model.Layers * (encodedSource.Calls / (double)_frames - 1);
                double compute = (body + head) * job.ProjectionBytes / worker.ComputeBytesPerSecond;
                if (job.CheckpointActivations)
                    compute += body * (1d - TensorTraining.RetainedLayers(model, job) / (double)model.Layers) *
                        job.WeightBytes / worker.ComputeBytesPerSecond;
                double link = 0;
                if (i > 0 && job.Training)
                {
                    // Batch packing is not known before tokenization. Charge one adapter
                    // exchange per estimated frame and both activation passes per token.
                    long steps = Math.Min(1_000_000L, _frames);
                    long calls = TensorTraining.Calls(model, job, slice, (long)Math.Min(positions, _frames), steps);
                    double traffic = TensorTraining.LinkBytes(model, job, slice, (long)positions, steps, estimate: true);
                    link = options.ExchangeSeconds(workers[0], worker, calls, traffic) / _frames;
                    outbound += traffic * options.BandwidthWeight / workers[0].LinkBytesPerSecond;
                }
                else if (i > 0)
                {
                    double phases = (model.StateSpace != null ? 2d : slice.Heads == 0 ? 1d :
                        model.CrossAttention == null ? 2d : 3d) * visits;
                    double calls = phases * _frames + projectionCalls + encodedSource.Calls + options.InferenceSequences;
                    double elements = model.StateSpace is { } state
                        ? (model.Width + (double)state.Projected) * model.Layers : phases * model.Width;
                    double traffic = (2 * elements * positions + (projectionCalls + encodedSource.Positions) *
                        model.Width) * sizeof(float) + routes;
                    if (slice.Heads != 0) traffic += positions * visits * job.PositionBytes(model) + choices;
                    link = options.ExchangeSeconds(workers[0], worker, calls, traffic) / _frames;
                    outbound += traffic * options.BandwidthWeight / workers[0].LinkBytesPerSecond;
                }
                stages[i] = new(worker.Id, range, memory, compute + link + cold / _frames);
                load = Math.Max(load, cold);
                critical = Math.Max(critical, compute + link);
            }
            double total = load + Math.Max(critical * _frames, outbound);
            if (double.IsFinite(total) && (_best == null || total < _best.ProjectedSeconds)) _best = new(stages, total);
        }
    }
}
