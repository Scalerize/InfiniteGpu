using System.Runtime.CompilerServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Execution;

public sealed record PredictedToken(int Id, float Score);
public sealed record StepReport(int Version, double Loss, double GradientNorm, int Examples);
public sealed record AdapterSnapshot(int Version, IReadOnlyList<byte[]> Stages);

/// <summary>Coordinates stage activations, sparse lookups, gradients and selected tokens.</summary>
public sealed partial class DecoderPipeline : IAsyncDisposable
{
    private readonly IDecoderStage[] _stages;
    private readonly IDecoderStage[] _participants;
    private readonly LookupRouting? _lookups;
    private readonly int _loopEntry, _loopExit;
    private readonly Workload _workload;
    private readonly DecoderConfig _config;
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim[]? _stageCalls;
    private readonly int _prefillDepth;
    private readonly int _contextBoundary;
    private int _version;
    private int _disposed;
    private volatile bool _requiresRestore;
    private int ProjectionStage => _stages[0].Definition.Projects ? 0 : _stages.Length - 1;
    public int Version => _version;

    public DecoderPipeline(IEnumerable<IDecoderStage> stages, int initialVersion = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialVersion);
        _version = initialVersion;
        _stages = stages.ToArray();
        _participants = _stages;
        if (_stages.Length == 0) throw new ArgumentException("At least one stage is required.");
        _workload = _stages[0].Definition.Workload;
        _config = _stages[0].Definition.Config;
        _config.Validate();
        _workload.Validate(_config.Shape);
        if (_stages.Any(static stage => stage.Definition.Layers.Slice != null))
        {
            if (!_workload.Training && (_workload.AdapterRank > 0) != (initialVersion > 0))
                throw new InvalidDataException("A tensor adapter requires a restored checkpoint version.");
            _stages = [new TensorParallelStage(_stages)];
        }
        var position = 0;
        foreach (var stage in _stages)
        {
            var definition = stage.Definition;
            definition.Layers.Validate(_config.NumHiddenLayers);
            if (definition.Layers.Start != position || definition.Workload != _workload ||
                definition.Config.Shape != _config.Shape || definition.Config.ModelType != _config.ModelType)
                throw new InvalidDataException("Stages do not form one ordered, complete model.");
            position = definition.Layers.End;
        }
        if (position != _config.NumHiddenLayers) throw new InvalidDataException("Incomplete decoder pipeline.");
        _lookups = LookupRouting.Create(_stages);
        if (_config.Latent?.Loop is { } loop)
        {
            _loopEntry = Array.FindIndex(_stages, s => loop.ContainsStart(s.Definition.Layers));
            _loopExit = Array.FindIndex(_stages, s => loop.ContainsEnd(s.Definition.Layers));
        }
        _slots = new SemaphoreSlim(Math.Max(1, _workload.EvaluationSlots));
        // A queue serializes a stage within one batch. Separate callers sharing the same pipeline
        // must also respect the transport's one-request-at-a-time contract.
        if (!_workload.Training && _workload.ConcurrentSequences > 1)
            _stageCalls = Array.ConvertAll(_stages, _ => new SemaphoreSlim(1, 1));
        _contextBoundary = ContextReplay.Boundary(_config.Shape, _workload);
        _prefillDepth = PrefillPlan(_config.Shape, _workload, _stages.Length).Depth;
    }

    public async IAsyncEnumerable<PredictedToken> GenerateAsync(int[] prompt, int maxTokens,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        _workload.RequireEvaluation();
        if (prompt.Length == 0 || maxTokens < 1 || (long)prompt.Length + maxTokens - 1 > _workload.ContextTokens)
            throw new ArgumentException("The prompt and requested output must fit the configured context.");
        if (_contextBoundary != int.MaxValue || _config.Hybrid?.Feedback != null || _config.Latent != null && _stages.Length > 1 ||
            _prefillDepth > 1 && prompt.Length > _workload.ChunkTokens)
        {
            await foreach (var item in GenerateBatchAsync([prompt], maxTokens, ct).ConfigureAwait(false))
                yield return item.Token;
            yield break;
        }
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        var session = Guid.NewGuid();
        try
        {
            EnsureReady();
            var position = 0;
            DecoderReply? reply = null;
            while (position < prompt.Length)
            {
                var chunk = Math.Min(_workload.ChunkTokens, prompt.Length - position);
                var ids = position == 0 && chunk == prompt.Length ? prompt : prompt.AsSpan(position, chunk).ToArray();
                reply = await ForwardAsync(DecoderOp.Decode, session, position, ids, ct,
                    skipProjection: position + chunk < prompt.Length).ConfigureAwait(false);
                position += chunk;
            }
            for (var i = 0; i < maxTokens; i++)
            {
                if (reply!.TokenId < 0 && ProjectionStage == 0)
                    reply = await SendAsync(0, new(DecoderOp.Project, session, position, _version, Activations: reply.Activations), ct);
                if (reply.TokenId < 0 || reply.TokenId >= _config.VocabSize || !float.IsFinite(reply.Score))
                    throw new InvalidDataException("Invalid prediction.");
                yield return new(reply.TokenId, reply.Score);
                if (_config.IsEnd(reply.TokenId) || i + 1 == maxTokens) yield break;
                reply = await ForwardAsync(DecoderOp.Decode, session, position++, [reply.TokenId], ct);
            }
        }
        finally
        {
            try { await CleanupAsync(new(DecoderOp.Release, session)); }
            finally { _slots.Release(); }
        }
    }

    public Task<StepReport> TrainStepAsync(int[] sequence, double learningRate, double maxGradientNorm,
        CancellationToken ct = default) => TrainBatchAsync([sequence], learningRate, maxGradientNorm, ct);

    /// <summary>
    /// Accumulate token-weighted microbatch gradients on one adapter version. Only a bounded number
    /// of forward graphs are alive. All stages must prepare before one global norm clip and update.
    /// </summary>
    public async Task<StepReport> TrainBatchAsync(IReadOnlyList<int[]> sequences, double learningRate,
        double maxGradientNorm, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequences);
        if (!_workload.Training || sequences.Count == 0 || !double.IsFinite(learningRate) ||
            learningRate is <= 0 or > 1 || !double.IsFinite(maxGradientNorm) || maxGradientNorm <= 0)
            throw new ArgumentException("Invalid adapter training batch.");
        var tokens = 0;
        foreach (var sequence in sequences)
        {
            ct.ThrowIfCancellationRequested();
            if (sequence is not { Length: >= 2 } || sequence.Length - 1 > _workload.ChunkTokens)
                throw new ArgumentException("Invalid training sequence.", nameof(sequences));
            for (int i = 0; i < sequence.Length; ++i)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                if ((uint)sequence[i] >= (uint)_config.VocabSize)
                    throw new ArgumentException("Invalid training token.", nameof(sequences));
            }
            tokens = checked(tokens + (sequence.Length - 1));
        }

        // Verify every physical rank (including ranks behind a single tensor stage)
        // before any remote call, retained activation or provisional update.
        foreach (var stage in _participants) stage.TrainingProfile.RequireStep();
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        var session = Guid.NewGuid();
        var committing = false;
        try
        {
            EnsureReady();
            if (_version == int.MaxValue) throw new InvalidOperationException("Adapter version exhausted.");
            var (loss, frames) = await AccumulateAsync(session, sequences, tokens, ct).ConfigureAwait(false);
            if (!double.IsFinite(loss) || loss < 0) throw new InvalidDataException("Invalid batch loss.");
            // Keep the original one-sequence wire format. A larger batch must be acknowledged as a whole.
            var expected = frames == 1 ? 0 : frames;
            var reports = await BroadcastAsync(new(DecoderOp.Prepare, session, expected, _version), ct).ConfigureAwait(false);
            var norm = Math.Sqrt(reports.Sum(x => x.SquaredNorm));
            if (!double.IsFinite(norm) || reports.Any(x => x.SquaredNorm < 0))
                throw new InvalidDataException("Invalid gradient norm.");
            var step = learningRate * (norm > maxGradientNorm ? maxGradientNorm / norm : 1);
            // Adapters update in FP32. Reject an unrepresentable scale before any stage commits,
            // including the case where clipping a large gradient underflows a finite learning rate.
            if (!(step > 0) || (norm > 0 && (float)step == 0))
                throw new ArithmeticException("The clipped learning rate is too small for FP32 adapters.");
            ct.ThrowIfCancellationRequested();
            committing = true;
            await BroadcastAsync(new(DecoderOp.Commit, session, expected, _version, StepSize: step), ct).ConfigureAwait(false);
            _version++;
            return new(_version, loss, norm, tokens);
        }
        catch
        {
            if (committing) _requiresRestore = true;
            await CleanupAsync(new(DecoderOp.Abort, session)).ConfigureAwait(false);
            throw;
        }
        finally { _slots.Release(); }
    }

    public async Task<AdapterSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        if (!_workload.Training) throw new InvalidOperationException("No adapters in this job.");
        foreach (var stage in _participants) stage.TrainingProfile.Require(DecoderOp.Snapshot);
        await _slots.WaitAsync(ct);
        try
        {
            EnsureReady();
            var replies = await BroadcastAsync(new(DecoderOp.Snapshot, Guid.NewGuid(), Version: _version), ct);
            return new(_version, replies.Select(r => r.Checkpoint is { Length: > 0 } bytes ? bytes :
                throw new InvalidDataException("Missing checkpoint.")).ToArray());
        }
        finally { _slots.Release(); }
    }

    public async Task RestoreAsync(AdapterSnapshot snapshot, CancellationToken ct = default)
    {
        // Check the complete envelope before sending anything. A missing later stage must never
        // partially replace the current adapters or force recovery on an otherwise healthy job.
        if (_workload.AdapterRank == 0 || !_workload.Training && _stages[0].Definition.Layers.Slice != null ||
            snapshot is not { Version: >= 0, Stages: not null } ||
            snapshot.Stages.Count != _stages.Length || snapshot.Stages.Any(s => s is not { Length: > 0 }))
            throw new ArgumentException("Invalid training checkpoint.");
        if (_workload.Training)
            foreach (var stage in _participants) stage.TrainingProfile.Require(DecoderOp.Restore);
        var acquired = 0;
        try
        {
            if (_workload.Training)
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
                acquired = 1;
            }
            else
            {
                // Inference can host several live KV caches. Do not disturb them or poison the
                // current version if a caller attempts a replacement during active generation.
                while (acquired < _workload.ConcurrentSequences)
                {
                    if (!_slots.Wait(0, ct)) throw new InvalidOperationException("Restore requires an idle decoder.");
                    acquired++;
                }
            }
            _requiresRestore = true;
            var session = Guid.NewGuid();
            for (var i = 0; i < _stages.Length; i++)
                await SendAsync(i, new(DecoderOp.Restore, session, Version: snapshot.Version, Checkpoint: snapshot.Stages[i]), ct);
            _version = snapshot.Version;
            _requiresRestore = false;
        }
        finally { if (acquired > 0) _slots.Release(acquired); }
    }

    private void EnsureReady()
    {
        if (_requiresRestore) throw new InvalidOperationException("Commit was interrupted. Restore the last complete checkpoint.");
    }

    private async ValueTask<DecoderReply> ForwardAsync(DecoderOp op, Guid session, int position, int[] ids,
        CancellationToken ct, bool skipProjection = false)
    {
        var reply = await SendAsync(0, new(op, session, position, _version, ids,
            SkipProjection: skipProjection && _stages.Length == 1), ct);
        var coordinates = reply.RotaryPositions;
        var addresses = reply.LookupRows;
        for (int i = 1; i < _stages.Length; i++)
        {
            if (reply.Activations?.Length != (long)ids.Length * _config.StateWidth)
                throw new InvalidDataException("Invalid intermediate activation length.");
            reply = await SendAsync(i, new(op, session, position, _version, Activations: reply.Activations,
                SkipProjection: skipProjection && i == _stages.Length - 1) { RotaryPositions = coordinates, LookupRows = _lookups?.Slice(i, ids.Length, addresses) }, ct);
        }
        return reply;
    }

    private Task<DecoderReply[]> BroadcastAsync(DecoderRequest request, CancellationToken ct) =>
        Task.WhenAll(_stages.Select((_, i) => SendAsync(i, request, ct).AsTask()));

    private async Task CleanupAsync(DecoderRequest request)
    {
        if (request.Op == DecoderOp.Release) request = request with { Version = _version };
        // Transport calls are themselves bounded. Preserve the original failure if a peer is gone.
        try { await BroadcastAsync(request, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { _requiresRestore = true; }
    }

    private async ValueTask<DecoderReply> SendAsync(int i, DecoderRequest request, CancellationToken ct)
    {
        var gate = _stageCalls?[i];
        if (gate != null) await gate.WaitAsync(ct).ConfigureAwait(false);
        DecoderReply response;
        try { response = await _stages[i].RunAsync(request, ct).ConfigureAwait(false); }
        finally { gate?.Release(); }
        if (request.Op is not (DecoderOp.Release or DecoderOp.Abort) &&
            response.Version != request.Version + (request.Op == DecoderOp.Commit ? 1 : 0))
            throw new InvalidDataException("Incompatible peer checkpoint version.");
        if (response.LookupRows != null && !(i == 0 && _lookups != null &&
            request.Op is DecoderOp.Decode or DecoderOp.Forward) &&
            !(request.Op is DecoderOp.Decode or DecoderOp.Revisit && i + 1 < _stages.Length &&
              _config.Latent?.Shared(_stages[i + 1].Definition.Layers.Start) == true))
            throw new InvalidDataException("Unexpected lookup addresses from peer.");
        bool grid = i == 0 && request.Op == DecoderOp.Decode && _stages.Length > 1 &&
            _workload.LeaderMediaFileBytes > 0 && _config.Axes != null;
        if (grid ? response.RotaryPositions?.Length != 3L * request.Tokens!.Length : response.RotaryPositions != null)
            throw new InvalidDataException("Unexpected rotary coordinates in decoder response.");
        return response;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<Exception>? failures = null;
        foreach (var stage in _stages)
        {
            try { await stage.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (_stageCalls != null)
            foreach (var gate in _stageCalls) gate.Dispose();
        _slots.Dispose();
        if (failures != null) throw new AggregateException("One or more decoder stages could not be released.", failures);
    }
}
