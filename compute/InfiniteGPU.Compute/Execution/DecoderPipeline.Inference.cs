using System.Runtime.CompilerServices;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Execution;

/// <summary>Sequence indexes the original prompt list. Position starts at zero within its generated continuation.</summary>
public sealed record BatchToken(int Sequence, int Position, PredictedToken Token, bool Final);

public sealed partial class DecoderPipeline
{
    private int _prefillBusy;

    /// <summary>
    /// Extra coordinator buffers to overlap successive prompt chunks. One prefill wave per
    /// pipeline, one request per stage. Workers still keep one KV state per requested sequence.
    /// </summary>
    public static long PrefillBufferBytes(TransformerShape shape, Workload job, int stages) =>
        PrefillPlan(shape, job, stages).Bytes;

    private static (int Depth, long Bytes) PrefillPlan(TransformerShape shape, Workload job, int stages)
    {
        bool conditional = shape.CrossAttention != null;
        if (job.TrainingOnly || stages <= 1 || shape.Latent?.Loop != null ||
            !conditional && job.ContextTokens <= job.ChunkTokens) return (1, 0);
        // Per additional chunk: a request, a reply and up to twice the activation size for the
        // encoded packet pool. Allow a further 128 KiB for message headers and transport fragments.
        const long limit = 16L << 20;
        long reservation = checked(4L * job.ChunkTokens * (sizeof(float) * (long)shape.StateWidth +
            shape.LookupBytes + job.PositionBytes(shape)) + (128L << 10));
        int chunks = conditional ? stages - 1 : 1 + (job.ContextTokens - 1) / job.ChunkTokens;
        int depth = Math.Min(Math.Min(stages, chunks), Math.Min(4, 1 + (int)(limit / reservation)));
        return (depth, (depth - 1) * reservation);
    }

    private sealed class PromptState(int row, int[] prompt, int boundary, int maxTokens)
    {
        public Guid Session { get; } = Guid.NewGuid();
        public int Row { get; } = row;
        public int[] Prompt { get; private set; } = prompt;
        public bool Extended => Prompt.Length > boundary;
        // Only a sequence that may cross the boundary needs its generated suffix.
        private int[]? _replay = prompt.Length <= boundary && boundary < int.MaxValue &&
            (long)prompt.Length + maxTokens - 1 > boundary ? new int[boundary + 1] : null;

        internal bool NeedsReplay(int next)
        {
            if (_replay == null) return false;
            _replay[Processed] = next;
            if (Processed < boundary) return false;
            // The new angles affect all earlier keys, including those from previous
            // layers. Rebuilding the prefix once avoids mixing incompatible caches.
            Prompt.CopyTo(_replay, 0);
            Prompt = _replay;
            _replay = null;
            Scheduled = Processed = 0;
            return true;
        }
        public int Scheduled { get; set; }
        public int Processed { get; set; }
        public int Generated { get; set; }
        public BatchToken? Final { get; set; }
        public int Releases { get; set; }
        public int Pass { get; set; }
        public int[]? LoopPositions { get; set; }
    }

    private readonly record struct InferenceReply(int Stage, Guid Session, DecoderOp Op, int Offset, int Length,
        DecoderReply Reply, int[]? Positions);

    /// <summary>
    /// Stream a continuously replenished batch. Tokens are ordered within each prompt. The terminal
    /// token, including EOS, has Final set after every stage releases the corresponding KV cache.
    /// Keep the prompt list and its arrays unchanged for the duration of enumeration. With
    /// stopAtContext enabled, each sequence stops independently at the last available position.
    /// </summary>
    public async IAsyncEnumerable<BatchToken> GenerateBatchAsync(IReadOnlyList<int[]> prompts, int maxTokens,
        [EnumeratorCancellation] CancellationToken ct = default, Func<int, int, bool>? stopAfterToken = null,
        bool stopAtContext = false)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        _workload.RequireEvaluation();
        ct.ThrowIfCancellationRequested();
        int count = prompts.Count;
        if (count == 0) throw new ArgumentException("At least one prompt is required.", nameof(prompts));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTokens);
        var feedback = _config.Hybrid?.Feedback;
        if (feedback != null && maxTokens > _workload.Frames)
            throw new ArgumentOutOfRangeException(nameof(maxTokens), "Codebook frame budget exceeded.");
        // Reject malformed later rows before the first peer sees any part of this batch.
        for (int i = 0; i < count; ++i)
        {
            var prompt = prompts[i];
            if (prompt is not { Length: > 0 } || prompt.Length > _workload.ContextTokens ||
                !stopAtContext && (long)prompt.Length + maxTokens - 1 > _workload.ContextTokens)
                throw new ArgumentException("Each prompt and its continuation must fit the configured context.", nameof(prompts));
            for (int j = 0; j < prompt.Length; ++j)
            {
                if ((j & 4095) == 0) ct.ThrowIfCancellationRequested();
                if ((uint)prompt[j] >= (uint)_config.VocabSize)
                    throw new ArgumentException("Invalid prompt token.", nameof(prompts));
            }
        }

        int last = _stages.Length - 1;
        int window = Math.Min(count, _workload.EvaluationSlots);
        var active = new Dictionary<Guid, PromptState>(window);
        var lookups = _lookups == null ? null : new LookupRouting.Pending(_lookups);
        var ready = Array.ConvertAll(_stages, _ => new Queue<DecoderRequest>());
        var busy = new bool[_stages.Length];
        var pending = new List<Task<InferenceReply>>(Math.Min(window, _stages.Length));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        int cursor = 0;
        // Pin one version across the batch. Additional slots are nonblocking so concurrent batches
        // sharing this pipeline cannot deadlock while waiting for one another's remaining slots.
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        int held = 1;
        bool delivering = false, overlapping = false;
        try
        {
            while (cursor < count || active.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                EnsureReady();
                while (cursor < count && active.Count < window)
                {
                    if (active.Count == held)
                    {
                        if (!_slots.Wait(0, ct)) break;
                        held++;
                    }
                    var state = new PromptState(cursor, prompts[cursor], _contextBoundary, maxTokens);
                    cursor++;
                    active.Add(state.Session, state);
                    BeginPrompt(state);
                }

                // At most one RPC runs on a stage. A synchronous local Torch call must not prevent
                // another stage from advancing a different sequence in the same pipeline.
                for (int stage = 0; stage <= last; stage++)
                {
                    if (busy[stage] || !ready[stage].TryDequeue(out var request)) continue;
                    busy[stage] = true;
                    int target = stage;
                    pending.Add(held == 1 && !overlapping || last == 0
                        ? ExecuteAsync(target, request)
                        : Task.Run(() => ExecuteAsync(target, request), token));
                }
                var finished = pending.Count == 1 ? pending[0] : await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                var (index, id, operation, offset, length, reply, positions) = await finished.ConfigureAwait(false);
                busy[index] = false;
                ct.ThrowIfCancellationRequested();
                var current = active[id];
                if (operation == DecoderOp.Release)
                {
                    if (--current.Releases != 0) continue;
                    if (current.Final == null)
                    {
                        BeginPrompt(current);
                        continue;
                    }
                    active.Remove(id);
                    if (held > 1 || cursor == count && active.Count == 0)
                    {
                        held--;
                        _slots.Release();
                    }
                    delivering = true;
                    yield return current.Final;
                    delivering = false;
                    continue;
                }

                if (operation is DecoderOp.Decode or DecoderOp.Revisit)
                {
                    int next = index + 1;
                    if (_loopEntry != _loopExit)
                    {
                        int cycles = _config.Latent!.Loop!.Cycles;
                        if (index == _loopEntry && current.Pass == 0) current.LoopPositions = positions;
                        if (index == _loopExit)
                        {
                            if (current.Pass < cycles)
                            {
                                current.Pass++;
                                next = _loopEntry;
                            }
                            else
                            {
                                current.Pass = 0;
                                positions = current.LoopPositions;
                                current.LoopPositions = null;
                            }
                        }
                        else if (index == _loopEntry && current.Pass == cycles) next = _loopExit;
                    }
                    if (next <= last)
                    {
                        if (reply.Activations?.Length != (long)length * _config.StateWidth)
                            throw new InvalidDataException("Invalid intermediate activation length.");
                        if (current.Pass > 0)
                        {
                            if (reply.LookupRows != null) throw new InvalidDataException("Unexpected repeat selections.");
                            ready[next].Enqueue(new(DecoderOp.Revisit, id, offset, _version, Activations: reply.Activations));
                            continue;
                        }
                        ready[next].Enqueue(new(DecoderOp.Decode, id, offset, _version,
                            Activations: reply.Activations,
                            SkipProjection: next == last && offset + length < current.Prompt.Length)
                            {
                                RotaryPositions = positions, ExtendedContext = current.Extended,
                                LookupRows = _config.Latent != null ? reply.LookupRows : lookups?.Forward(next, id, offset, length, reply)
                            });
                        continue;
                    }
                    if (offset != current.Processed) throw new InvalidDataException("Out-of-order decoder response.");
                    current.Processed += length;
                    if (current.Processed < current.Prompt.Length)
                    {
                        // Only the last stage can return a credit. A slow peer cannot accumulate
                        // an unbounded queue of activations, even for a million-token prompt.
                        if (current.Scheduled < current.Prompt.Length) EnqueueInput(current);
                        continue;
                    }
                    if (overlapping)
                    {
                        overlapping = false;
                        Volatile.Write(ref _prefillBusy, 0);
                    }
                    if (ProjectionStage != last || feedback != null && _stages[last].Definition.Layers.Slice == null)
                    {
                        if (reply.Activations?.Length != _config.HiddenSize)
                            throw new InvalidDataException("Invalid final activation length.");
                        ready[ProjectionStage].Enqueue(new(DecoderOp.Project, id, current.Processed, _version,
                            Activations: reply.Activations));
                        continue;
                    }
                }

                if ((uint)reply.TokenId >= (uint)(feedback?.Codes.CodebookSize ?? _config.VocabSize) || !float.IsFinite(reply.Score))
                    throw new InvalidDataException("Invalid prediction.");
                int position = current.Generated++;
                bool final = stopAfterToken?.Invoke(current.Row, reply.TokenId) == true ||
                    current.Generated == maxTokens || current.Processed == _workload.ContextTokens ||
                    (feedback != null ? feedback.Codes.Eos == reply.TokenId : _config.IsEnd(reply.TokenId));
                var result = new BatchToken(current.Row, position, new(reply.TokenId, reply.Score), final);
                if (final || current.NeedsReplay(reply.TokenId))
                {
                    current.Releases = _stages.Length;
                    var release = new DecoderRequest(DecoderOp.Release, id, Version: _version);
                    foreach (var queue in ready) queue.Enqueue(release);
                    if (final)
                    {
                        current.Final = result;
                        continue;
                    }
                }
                else
                {
                    // Codebook frames remain private to their predictor.
                    EnqueueInput(current, feedback?.StartToken ?? reply.TokenId);
                }
                delivering = true;
                yield return result;
                delivering = false;
            }
        }
        finally
        {
            // A failed consumer, cancellation or a peer exception can leave several calls in flight.
            // Drain them before cleanup so no late Decode recreates a released cache.
            try
            {
                if (pending.Count != 0)
                {
                    // Interrupting an ordered remote frame would permanently disconnect its channel.
                    // On an ordinary early break, finish the outstanding bounded calls first.
                    if (!delivering) await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await ((Task)Task.WhenAll(pending)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally
            {
                try
                {
                    foreach (var id in active.Keys)
                        await CleanupAsync(new(DecoderOp.Release, id)).ConfigureAwait(false);
                }
                finally
                {
                    if (overlapping) Volatile.Write(ref _prefillBusy, 0);
                    if (held != 0) _slots.Release(held);
                }
            }
        }

        void BeginPrompt(PromptState state)
        {
            EnqueueInput(state);
            // Distinct active prompts already fill the pipeline. For a single sequence,
            // send successive chunks through different stages under the same KV session.
            if (window == 1 && state.Scheduled < state.Prompt.Length && _prefillDepth > 1 &&
                Interlocked.CompareExchange(ref _prefillBusy, 1, 0) == 0)
            {
                overlapping = true;
                for (int i = 1; i < _prefillDepth && state.Scheduled < state.Prompt.Length; i++)
                    EnqueueInput(state);
            }
        }

        void EnqueueInput(PromptState row, int? previous = null)
        {
            int offset = row.Scheduled;
            int[] ids;
            if (previous is { } tokenId) ids = [tokenId];
            else
            {
                int n = Math.Min(_workload.ChunkTokens, row.Prompt.Length - offset);
                ids = n == row.Prompt.Length ? row.Prompt : row.Prompt.AsSpan(offset, n).ToArray();
            }
            row.Scheduled += ids.Length;
            ready[0].Enqueue(new(DecoderOp.Decode, row.Session, offset, _version, Tokens: ids,
                SkipProjection: last == 0 && row.Scheduled < row.Prompt.Length) { ExtendedContext = row.Extended });
        }

        async Task<InferenceReply> ExecuteAsync(int index, DecoderRequest request)
        {
            var reply = await SendAsync(index, request, token).ConfigureAwait(false);
            int length = request.Tokens?.Length ?? (request.Activations?.Length ?? 0) / _config.StateWidth;
            return new(index, request.Session, request.Op, request.Position, length, reply,
                request.RotaryPositions ?? reply.RotaryPositions);
        }
    }
}
