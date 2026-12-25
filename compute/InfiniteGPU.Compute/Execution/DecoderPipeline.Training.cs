namespace InfiniteGPU.Compute.Execution;

public sealed partial class DecoderPipeline
{
    // One RPC per stage at a time, even on a transport that cannot multiplex. FIFO in each direction
    // preserves accumulation order. Ready backwards and projections take priority to free live graphs.
    private sealed class StageQueue
    {
        private readonly Queue<DecoderRequest> _forward = new();
        private readonly Queue<DecoderRequest> _backward = new();
        public bool Busy { get; set; }
        public void Add(DecoderRequest request) =>
            (request.Op == DecoderOp.Forward ? _forward : _backward).Enqueue(request);

        public DecoderRequest? Start()
        {
            if (Busy || !_backward.TryDequeue(out var next) && !_forward.TryDequeue(out next)) return null;
            Busy = true;
            return next;
        }
    }

    private readonly record struct Transfer(int Stage, int Index, DecoderOp Op, DecoderReply Reply);
    private readonly record struct Supervision(int[] Targets, int[]? Lengths);

    // When a small batch fits in one pipeline wave, filling the first frame completely can leave
    // the other stages idle. Find the smallest safe peak for contiguous groups, without reordering.
    // A single frame already fitting the whole update is kept intact. Longer native sequences and
    // batches spanning multiple waves retain the full chunk size to minimize their RPC count.
    private int SelectPackingLimit(IReadOnlyList<int[]> sequences, int tokens, int window, CancellationToken ct)
    {
        var maximum = Math.Min(DecoderRequest.MaxPackedTokens, _workload.ChunkTokens);
        var slots = Math.Min(window, _stages.Length);
        if (slots == 1 || tokens <= maximum && sequences.Count <= DecoderRequest.MaxPackedSequences ||
            tokens > slots * maximum || !Fits(maximum))
            return maximum;

        var low = (tokens - 1) / slots + 1;
        var high = maximum;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Fits(middle)) high = middle;
            else low = middle + 1;
        }
        return low;

        // All lengths are positive, so taking the longest feasible prefix minimizes the frame count.
        bool Fits(int capacity)
        {
            ct.ThrowIfCancellationRequested();
            int frames = 1, occupied = 0, segments = 0;
            foreach (var sequence in sequences)
            {
                var length = sequence.Length - 1;
                if (length > capacity) return false;
                if (occupied + length > capacity || segments == DecoderRequest.MaxPackedSequences)
                {
                    if (++frames > slots) return false;
                    occupied = segments = 0;
                }
                occupied += length;
                ++segments;
            }
            return true;
        }
    }

    // Consecutive short sequences share one dense tensor and weight read, without padding. A single
    // sequence longer than the packing limit is still allowed up to the configured native chunk size.
    private static (int[] Inputs, Supervision Labels) Pack(IReadOnlyList<int[]> sequences, ref int cursor, int limit)
    {
        var first = cursor++;
        var tokens = sequences[first].Length - 1;
        while (cursor < sequences.Count && cursor - first < DecoderRequest.MaxPackedSequences &&
               sequences[cursor].Length - 1 <= limit - tokens)
            tokens += sequences[cursor++].Length - 1;
        if (cursor - first == 1) return (sequences[first][..^1], new(sequences[first][1..], null));

        var inputs = GC.AllocateUninitializedArray<int>(tokens);
        var targets = GC.AllocateUninitializedArray<int>(tokens);
        var lengths = new int[cursor - first];
        var offset = 0;
        for (var index = first; index < cursor; ++index)
        {
            var source = sequences[index].AsSpan();
            source[..^1].CopyTo(inputs.AsSpan(offset));
            source[1..].CopyTo(targets.AsSpan(offset));
            lengths[index - first] = source.Length - 1;
            offset += source.Length - 1;
        }
        return (inputs, new(targets, lengths));
    }

    private async Task<(double Loss, int Frames)> AccumulateAsync(Guid session, IReadOnlyList<int[]> sequences, int tokens,
        CancellationToken ct)
    {
        var last = _stages.Length - 1;
        var window = last == 0 ? 1 : Math.Min(sequences.Count, _workload.ConcurrentSequences);
        var packingLimit = SelectPackingLimit(sequences, tokens, window, ct);
        var active = new Dictionary<int, Supervision>(window);
        var lookups = _lookups == null ? null : new LookupRouting.Pending(_lookups);
        var stages = Array.ConvertAll(_stages, _ => new StageQueue());
        var running = new List<Task<Transfer>>(Math.Min(window, stages.Length));
        var cursor = 0;
        var admitted = 0;
        var completed = 0;
        double sum = 0;
        using var barrier = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = barrier.Token;
        try
        {
            while (cursor < sequences.Count || active.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                while (cursor < sequences.Count && active.Count < window)
                {
                    var (inputs, labels) = Pack(sequences, ref cursor, packingLimit);
                    active.Add(admitted, labels);
                    stages[0].Add(new(DecoderOp.Forward, session, admitted, _version, inputs,
                        SequenceLengths: labels.Lengths));
                    admitted++;
                }

                for (var stage = 0; stage <= last; stage++)
                {
                    if (stages[stage].Start() is not { } next) continue;
                    var target = stage;
                    // A local Torch stage can run synchronously. Keep the coordinator available for
                    // completions from other devices, without a thread-pool hop in the serial case.
                    running.Add(window == 1
                        ? ExecuteAsync(target, next)
                        : Task.Run(() => ExecuteAsync(target, next), token));
                }
                var finished = running.Count == 1 ? running[0] : await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(finished);
                var (index, micro, op, reply) = await finished.ConfigureAwait(false);
                stages[index].Busy = false;
                var supervision = active[micro];
                var count = supervision.Targets.Length;
                var data = reply.Activations;
                if (op == DecoderOp.Forward)
                {
                    if (index < last)
                    {
                        CheckShape(data, count, _config.StateWidth);
                        stages[index + 1].Add(new(DecoderOp.Forward, session, micro, _version,
                            Activations: data, SequenceLengths: supervision.Lengths)
                            { LookupRows = lookups?.Forward(index + 1, session, micro, count, reply) });
                    }
                    else
                    {
                        if (ProjectionStage != last) CheckShape(data, count, _config.HiddenSize);
                        var weight = count == tokens ? 0 : (double)count / tokens;
                        stages[ProjectionStage].Add(new(DecoderOp.Loss, session, micro, _version,
                            supervision.Targets, data, weight));
                    }
                    continue;
                }

                var previous = index - 1;
                if (op == DecoderOp.Loss)
                {
                    if (!double.IsFinite(reply.Loss) || reply.Loss < 0)
                        throw new InvalidDataException("Invalid training loss.");
                    sum += reply.Loss * count;
                    // A tied output projected on the embedding stage only differentiated its projection.
                    if (ProjectionStage != last) previous = last;
                }
                if (previous >= 0)
                {
                    CheckShape(data, count, previous == last ? _config.HiddenSize : _config.StateWidth);
                    stages[previous].Add(new(DecoderOp.Backward, session, micro, _version, Activations: data));
                }
                else
                {
                    if (completed != micro) throw new InvalidOperationException("Out-of-order gradient.");
                    active.Remove(micro);
                    completed++;
                }
            }
            return (sum / tokens, admitted);
        }
        catch
        {
            // Abort may clear a live graph. A broken transport cancellation callback must
            // neither bypass the drain nor replace the original failure.
            await barrier.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)Task.WhenAll(running)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        async Task<Transfer> ExecuteAsync(int index, DecoderRequest request)
        {
            var reply = await SendAsync(index, request, token).ConfigureAwait(false);
            return new(index, request.Position, request.Op, reply);
        }

        static void CheckShape(float[]? data, int length, int width)
        {
            if (data?.Length != (long)length * width)
                throw new InvalidDataException("Invalid training activation or gradient length.");
        }
    }
}
