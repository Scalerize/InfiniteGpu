using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Compute.Planning;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>A single model-parallel stage, with a bounded set of sequence caches and one synchronous training step.</summary>
public sealed partial class DecoderStage : IDecoderStage
{
    private readonly StageWeights _weights;
    private readonly AdaptiveMatrix? _matrix;
    internal AdaptiveMatrix? Matrix => _matrix;
    internal FusionPolicy AttentionFusion { get; }
    internal FusionPolicy FeedForwardFusion { get; }
    private readonly DecoderBlock[] _blocks;
    private readonly ResidualMixer? _finalMixer;
    private readonly LayerLookups? _lookups;
    private readonly SelectiveStateBlock[]? _stateBlocks;
    private readonly GatedDecoder? _gated;
    private readonly HybridStack? _hybrid;
    private IDecoderMedia? _media;
    private IDecoderFeedback? _feedback;
    private readonly AdapterSet _adapters;
    private readonly TransformerShape _shape;
    private readonly Device _device;
    private readonly string? _scratchDirectory;
    private readonly AttentionWorkspace? _attentionWorkspace;
    private readonly IFrozenLinearDevice? _deviceExtension;
    private readonly Dictionary<Guid, SequenceState> _sequences = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid? _training;
    private bool _disposed;
    private int _version;
    private readonly RotaryFactors? _factorTables;
    private float[]? _rotaryFrequencies;
    private float[]? _extendedFrequencies;
    private float[]? _slidingFrequencies;

    public StageDefinition Definition { get; }
    public DecoderTrainingProfile TrainingProfile { get; }
    public int MappedFiles => _weights.MappingCount;

    internal void AttachMedia(IDecoderMedia media)
    {
        if (!Definition.First || Definition.Workload.LeaderMediaFileBytes == 0 || _media != null || _sequences.Count > 0)
            throw new InvalidOperationException("Expected a fresh media decoder leader.");
        _media = media;
    }

    internal ICodebookWeights AttachFeedback(IDecoderFeedback feedback)
    {
        if (!Definition.First || _shape.Hybrid?.Feedback == null || _feedback != null || _sequences.Count > 0)
            throw new InvalidOperationException("Expected a fresh codebook decoder leader.");
        _feedback = feedback;
        return _weights;
    }

    public DecoderStage(StageDefinition definition, IWeights weights, long budgetBytes, Device? device = null,
        CancellationToken ct = default, IFrozenLinearDevice? deviceExtension = null, string? scratchDirectory = null)
    {
        definition.Validate(budgetBytes);
        Definition = definition;
        var shape = definition.Config.Shape;
        _groupLayers = PipelinePlanner.CheckpointLayers(shape, definition.Workload, definition.Layers);
        _device = device ?? CPU;
        if (definition.Workload.Training)
            TrainingProfile = QualifyTraining(definition, _device, ct);
        _scratchDirectory = scratchDirectory;
        _deviceExtension = deviceExtension;
        _factorTables = definition.Layers.Slice is { Heads: 0 } ? null : RotaryWeights.Read(shape, weights);
        _weights = new StageWeights(weights, definition, _device, ct, deviceExtension != null);
        _shape = _weights.LocalShape;
        if (definition.Workload.AttentionPageTokens > 0 && definition.Layers.Slice is not { Heads: 0 })
            _attentionWorkspace = new(_shape, definition.Workload);
        AttentionFusion = _weights.GroupPolicy(_shape.Width, _shape.ProjectedQueryWidth, _shape.KeyValueWidth, _shape.KeyValueWidth);
        FeedForwardFusion = _weights.GroupPolicy(_shape.Width, _shape.Expansion, _shape.Expansion);
        int rank = AdapterLayout.Empty(shape, definition.Layers) ? 0 : definition.Workload.AdapterRank;
        _adapters = new AdapterSet(rank, _device,
            restoreOnly: definition.Layers.Slice != null && !definition.Workload.Training,
            training: definition.Layers.Slice != null && definition.Workload.Training ? definition : null);
        if (definition.Workload is { MatrixWorkspaceBytes: > 0, WeightBytes: 4 } work &&
            deviceExtension == null && _device.type == DeviceType.CPU)
            _matrix = new(work.MatrixWorkspaceBytes, work.MatrixRelativeTolerance);
        try
        {
            if (_shape.CrossAttention != null)
            {
                _conditional = new(definition, _weights, _matrix, _deviceExtension);
                _blocks = [];
                return;
            }
            if (_shape.StateSpace != null)
            {
                IGatedWeights source = new HybridStageWeights(_weights, _shape, _matrix, _deviceExtension);
                if (_adapters.Enabled) source = new AdaptedWeights(source, _shape, definition.Layers, _adapters);
                _stateBlocks = Enumerable.Range(definition.Layers.Start, definition.Layers.Count)
                    .Select(i => new SelectiveStateBlock(source, _shape, i, _weights.Gradient, _weights.StateSegment)).ToArray();
                _blocks = [];
                return;
            }
            if (_shape.Hybrid != null || definition.Config.Gated != null)
            {
                IGatedWeights source = _shape.Hybrid != null
                    ? new HybridStageWeights(_weights, _shape, _matrix, _deviceExtension) : _weights;
                if (_adapters.Enabled) source = new AdaptedWeights(source, _shape, definition.Layers, _adapters);
                if (_shape.Hybrid is { } hybrid) _hybrid = new(source, hybrid.Prefix, hybrid.Geometry);
                else _gated = new(source, definition.Config.Gated!, _shape);
                _blocks = [];
                return;
            }
            if (_shape.Delta?.Streams is { } streams)
            {
                if (definition.Last)
                    _finalMixer = new(_weights, _shape.LayerRoot + "hyper_connection_mixer.",
                        _shape.Width, streams.Count, _shape.Epsilon);
                if (streams.Lexical != null && !_weights.TensorFollower)
                    _lookups = new(streams.Lexical, _shape, definition, _weights);
            }
            _blocks = Enumerable.Range(definition.Layers.Start, definition.Layers.Count)
                .Select(i => new DecoderBlock(_weights, _shape, i, _adapters, AttentionFusion, FeedForwardFusion,
                    _matrix, _deviceExtension, indexedRows: !definition.First)).ToArray();
        }
        catch
        {
            _matrix?.Dispose();
            _weights.Dispose();
            _adapters.Dispose();
            throw;
        }
    }

    public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Run(request, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Used only on the private, disposable calculation channel. A failed import
    /// leaves the stage unavailable. No network request can issue this operation.</summary>
    public void TransferCheckpoint(Stream pipe, int version, bool restore, CancellationToken ct)
    {
        _gate.Wait(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Definition.Workload.Training) TrainingProfile.Require(restore ? DecoderOp.Restore : DecoderOp.Snapshot);
            if (version < 0 || _sequences.Count != 0 || _training.HasValue || Definition.Workload.AdapterRank == 0 ||
                Definition.Layers.Slice != null && !Definition.Workload.Training &&
                    (!restore || version == 0 || _version != 0 || !Definition.Workload.InferenceOnly) ||
                !restore && Definition.Layers.Slice is { Index: > 0 } ||
                !restore && (!Definition.Workload.Training || version != _version))
                throw new InvalidOperationException("Checkpoint transfer requires an idle adapter stage.");
            _adapters.Transfer(Definition, pipe, restore, ct);
            if (restore) _version = version;
        }
        finally { _gate.Release(); }
    }

    private DecoderReply Run(DecoderRequest request, CancellationToken ct)
    {
        if (request.Session == Guid.Empty) throw new ArgumentException("Session id is required.");
        request.ValidatePacking();
        if (Definition.Workload.Training) TrainingProfile.Require(request.Op);
        bool tensorTraining = Definition.Layers.Slice != null && Definition.Workload.Training;
        if (!tensorTraining && Definition.Layers.Slice != null && (request.Version != _version ||
            Definition.Workload.AdapterRank > 0 && _version == 0))
            throw new InvalidOperationException("The assigned adapter version must be restored before inference.");
        if (tensorTraining ? request.Op is not (DecoderOp.Loss or DecoderOp.Prepare or DecoderOp.Commit or
                DecoderOp.Abort or DecoderOp.Snapshot or DecoderOp.Restore) && request.Op < DecoderOp.TensorTrainInput :
            request.Op is not (DecoderOp.Release or DecoderOp.Source) &&
            (request.Op >= DecoderOp.TensorInput) != (Definition.Layers.Slice != null))
            throw new InvalidDataException("Unexpected operation for the assigned decoder.");
        if (request.LookupRows != null && request.Op is not (DecoderOp.TensorFeedForward or DecoderOp.TensorAttention) &&
            (Definition.First || _lookups == null && _shape.Latent == null))
            throw new InvalidDataException("Unexpected remote lookup addresses.");
        if (request.Op == DecoderOp.Release)
        {
            ReleaseSequence(request.Session);
            _source?.Release(request.Session);
            _media?.Release(request.Session);
            _feedback?.Release(request.Session);
            return new(_version);
        }
        if (request.Op == DecoderOp.Abort)
        {
            if (_training == request.Session)
            {
                DiscardTraining();
                _matrix?.ClearCache();
            }
            return new(_version);
        }
        if (request.Op == DecoderOp.Restore)
        {
            if (_sequences.Count > 0 || _training.HasValue || Definition.Workload.AdapterRank == 0 || request.Version < 0)
                throw new InvalidOperationException("Checkpoint restore requires an idle training stage.");
            _adapters.Restore(request.Checkpoint ?? throw new InvalidDataException("Missing checkpoint bytes."));
            _version = request.Version;
            return new(_version);
        }
        if (request.Version != _version) throw new InvalidOperationException("Model version mismatch.");

        using var scope = NewDisposeScope();
        if (Definition.Layers.Slice != null && !tensorTraining)
        {
            Definition.Workload.RequireEvaluation();
            using var disabled = inference_mode();
            if (request.Op == DecoderOp.Source) return Source(request, ct);
            return TensorStep(request, ct);
        }
        if (request.Op is DecoderOp.Decode or DecoderOp.Project or DecoderOp.Source or DecoderOp.Revisit)
        {
            Definition.Workload.RequireEvaluation();
            if (_training.HasValue) throw new InvalidOperationException("Training transaction is pending.");
            // A trainable stage may lazily materialize weights during a validation pass.
            // Keep those tensors usable by the next autograd graph.
            using var disabled = Definition.Workload.Training ? no_grad() : inference_mode();
            if (request.Op == DecoderOp.Source) return Source(request, ct);
            return request.Op == DecoderOp.Project ? Project(request, ct) : Decode(request, ct);
        }
        if (!Definition.Workload.Training || _sequences.Count > 0)
            throw new InvalidOperationException("Expected an idle trainable stage.");
        if (request.Op == DecoderOp.Snapshot && !_training.HasValue && Definition.Layers.Slice is not { Index: > 0 })
            return new(_version, Checkpoint: _adapters.Snapshot(Definition));

        // Autograd state belongs to the calling thread, not to the stage. A packed
        // pipeline can resume on a thread whose caller disabled gradient tracking.
        // Run the entire synchronous command in training mode and restore that
        // thread even if a cancellation interrupts a forward or backward pass.
        using var recording = is_inference_mode_enabled() ? inference_mode(false) : null;
        using var gradients = enable_grad(true);
        _matrix?.BeginTrainingPass();
        if (_weights.Gradient is not { } step) return Train(request, ct);
        step.Cancellation = ct;
        try
        {
            var reply = Train(request, ct);
            step.Check();
            return reply;
        }
        catch
        {
            // A missing gradient can be a consequence of an intercepted native
            // callback failure. Surface its original cause to the host.
            step.Check();
            throw;
        }
        finally { step.Reset(); }
    }

    private string Head => _shape.Hybrid?.Head ?? (_shape.Tied ? WeightLayout.Tokens(_shape) : _shape.HeadName);

    private Tensor FinalNorm(Tensor hidden, CancellationToken ct) => _finalMixer != null
        ? _finalMixer.Finish(hidden, ct)
        : _shape.StateSpace is { } state
        ? DecoderBlock.Normalize(hidden.to_type(_weights[state.Normalization].dtype), _weights[state.Normalization], _shape.Epsilon)
        : _conditional?.FinalNorm(hidden) ?? _hybrid?.FinalNorm(hidden) ?? _gated?.FinalNorm(hidden) ?? (_shape.Absolute is { } layout
        ? nn.functional.layer_norm(hidden, [(long)_shape.Width], _weights[layout.Norm + "weight"],
            _weights[layout.Norm + "bias"], _shape.Epsilon)
        : DecoderBlock.Normalize(hidden, _weights[_shape.LayerRoot + "norm.weight"], _shape.Epsilon));

    // Only the local multimodal adapter can replace embeddings. A remote peer supplies ordinary token IDs.
    internal DecoderReply PrefillPrompt(Guid session, int[] tokens, int placeholder, Tensor? media, CancellationToken ct,
        RotaryGridMap? coordinates = null)
    {
        _gate.Wait(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (session == Guid.Empty || !Definition.First || !Definition.Last || Definition.Workload.Training ||
                Definition.Layers.Slice != null ||
                _training.HasValue || _sequences.ContainsKey(session))
                throw new InvalidOperationException("Expected a fresh local inference session.");
            if (tokens.Length == 0 || tokens.Length > Definition.Workload.ContextTokens)
                throw new InvalidDataException("Invalid prompt length.");
            if (media is not null && (media.ndim != 2 || media.size(1) != _shape.Width ||
                    tokens.Count(id => id == placeholder) != media.size(0)))
                throw new InvalidDataException("Media tokens do not match projected patches.");
            using var guard = inference_mode();
            int offset = 0, patch = 0;
            try
            {
                DecoderReply reply;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    using var scope = NewDisposeScope();
                    int count = Math.Min(tokens.Length - offset, Definition.Workload.ChunkTokens);
                    var ids = count == tokens.Length ? tokens : tokens.AsSpan(offset, count).ToArray();
                    var request = new DecoderRequest(DecoderOp.Decode, session, offset, Tokens: ids,
                        SkipProjection: offset + count < tokens.Length);
                    Tensor? embeddings = null;
                    if (media is not null && Array.IndexOf(ids, placeholder) >= 0)
                    {
                        embeddings = LoadInput(request, out _, ct);
                        var rows = Enumerable.Range(0, count).Where(i => ids[i] == placeholder).Select(i => (long)i).ToArray();
                        var slice = media.narrow(0, patch, rows.Length).to(embeddings.dtype, _device);
                        embeddings.index_copy_(0, tensor(rows, device: _device), slice);
                        patch += rows.Length;
                    }
                    reply = Decode(request, ct, embeddings, coordinates);
                    offset += count;
                } while (offset < tokens.Length);
                return reply;
            }
            catch
            {
                ReleaseSequence(session);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private void ReleaseSequence(Guid session)
    {
        if (!_sequences.Remove(session, out var state)) return;
        try { state.Dispose(); }
        finally
        {
            if (Definition.Workload.Training && _sequences.Count == 0) _attentionWorkspace?.Clear();
        }
    }

    private DecoderReply Decode(DecoderRequest request, CancellationToken ct, Tensor? embedded = null,
        RotaryGridMap? localCoordinates = null)
    {
        int context = Definition.Workload.ContextTokens;
        bool revisit = request.Op == DecoderOp.Revisit;
        if (revisit && _shape.Latent?.Loop?.Visits(Definition.Layers) is not > 1)
            throw new InvalidDataException("This stage does not repeat.");
        if (request.Position < 0 || request.Position >= context)
            throw new InvalidDataException("Context size exceeded.");
        if (_sequences.TryGetValue(request.Session, out var state))
        {
            if (state.Length != request.Position) throw new InvalidOperationException("Out-of-order decoder chunk.");
        }
        else if (revisit || request.Position != 0 || _sequences.Count >= Definition.Workload.EvaluationSlots)
            throw new InvalidOperationException("Sequence is unavailable or capacity is exhausted.");
        if (_shape.CrossAttention is { } source && (state == null || state.SourceRows <= 0 ||
            !source.VariableRows && state.SourceRows != source.SourceRows))
            throw new InvalidDataException("Incomplete encoder activation.");

        // Reject stale offsets before reading any embedding rows or copying a hidden state.
        int count = embedded is null ? 0 : checked((int)embedded.size(0));
        var input = revisit ? Import(request.Activations, count = request.Activations!.Length / _shape.Width)
            : embedded ?? LoadInput(request, out count, ct);
        if (request.Position > context - count) throw new InvalidDataException("Context size exceeded.");
        if (_shape.CrossAttention is { } conditional && count > 1 && request.Position + count > conditional.PrefixTokens)
            throw new InvalidDataException("Only a conditional prefix may contain multiple target rows.");
        var threshold = _shape.Scaling is { Adaptive: true } scaling ? scaling.OriginalContext : int.MaxValue;
        bool extended = request.ExtendedContext || request.Position + count > threshold;
        if (extended && threshold >= context || state != null && state.ExtendedContext != extended)
            throw new InvalidDataException("A frequency change requires a fresh attention cache.");
        if (state == null)
        {
            state = new SequenceState(_shape, Definition.Layers, Definition.Workload, _scratchDirectory, _attentionWorkspace)
                { Coordinates = localCoordinates ?? _media?.Coordinates, ExtendedContext = extended };
            _sequences.Add(request.Session, state);
        }
        try
        {
            ObservePrefix(state, request);
            var positions = revisit ? state.Latent!.Positions :
                state.Coordinates?.Read(request.Position, count) ?? request.RotaryPositions;
            ValidateCoordinates(positions, state, request.Position, count);
            state.Latent?.Begin(request, count, positions);
            var result = Transform(input, count, request.Position, state, ct, coordinates: positions,
                lookups: _lookups?.Receive(request, count) ?? default);
            ct.ThrowIfCancellationRequested();
            bool pending = state.Latent?.Cycle > 0;
            if (!pending) state.Length += count;
            if (!Definition.Last || pending)
                return new(_version, Export(result))
                {
                    RotaryPositions = Definition.First && !revisit ? positions : null,
                    LookupRows = state.Latent?.Outgoing() ?? _lookups?.Send(request, state, ct)
                };
            if (state.Latent?.SkipProjection ?? request.SkipProjection) return new(_version);
            var last = FinalNorm(result.narrow(0, count - 1, 1), ct);
            return Definition.Projects && _shape.Hybrid?.Feedback == null ? SelectToken(last, ct, state) : new(_version, Export(last));
        }
        catch
        {
            // Some layers may have appended a partial chunk. The transport may already be gone,
            // so release local state here as well as accepting a later idempotent Release.
            ReleaseSequence(request.Session);
            throw;
        }
    }

    private void ValidateCoordinates(int[]? positions, SequenceState state, int position, int count)
    {
        bool expected = state.Coordinates != null || Definition.Workload.PositionBytes(_shape) != 0;
        if (positions == null ? expected : !expected || _shape.Axes == null || positions.Length != 3L * count)
            throw new InvalidDataException("Unexpected rotary coordinates for this decoder.");
        if (positions != null && !Definition.First)
            for (int i = 0; i < positions.Length; i++)
                if ((uint)positions[i] > position + i / 3)
                    throw new InvalidDataException("Rotary coordinate exceeds its cache offset.");
    }

    private DecoderReply Project(DecoderRequest request, CancellationToken ct)
    {
        if (!Definition.Projects || Definition.Last && _feedback == null || !_sequences.TryGetValue(request.Session, out var state)
            || request.Position != state.Length)
            throw new InvalidOperationException("Invalid output projection.");
        var input = Import(request.Activations, 1);
        return _feedback == null ? SelectToken(input, ct, state) : new(_version, TokenId: _feedback.Project(request, input, ct));
    }

    private (double Multiplier, double Cap)? OutputScale =>
        _gated?.OutputScale ?? (_shape.Residuals?.FinalCap is { } cap ? (1, cap) : null);

    private DecoderReply SelectToken(Tensor features, CancellationToken ct = default, SequenceState? state = null)
    {
        var slice = Definition.Layers.Slice;
        var scores = _gated?.Scores(features, ct) ??
            ScoreCap.Apply(_shape.Tied && slice is { Index: 0, TokenCount: > 0 }
                ? _weights.TiedScores(features, slice, ct, _deviceExtension)
                : _weights.Projection(Head).Project(features, null, ct, null, _deviceExtension), OutputScale);
        if (_conditional != null) return ConditionalToken(scores, state!);
        if (slice is { TokenCount: > 0 } && scores.numel() != slice.TokenCount)
            throw new InvalidDataException("Vocabulary projection has the wrong number of rows.");
        if (MediaTextScores.Apply(scores, _shape.Hybrid, Definition.Workload.LeaderMediaFileBytes > 0,
            slice?.FirstToken ?? 0) && slice is { TokenCount: > 0 })
            return new(_version, TokenId: slice.FirstToken, Score: float.MinValue);
        var (maximum, index) = scores.view(-1).max(0);
        var best = checked((int)index.item<long>() + (slice?.FirstToken ?? 0));
        var score = maximum.to_type(ScalarType.Float32).item<float>();
        if (!float.IsFinite(score)) throw new ArithmeticException("Invalid token score.");
        return new(_version, TokenId: best, Score: score);
    }

    private Tensor Transform(Tensor input, int count, int position, SequenceState? sequence, CancellationToken ct,
        int[]? lengths = null, LayerRange? group = null, int[]? coordinates = null, LookupBatch lookups = default)
    {
        var layers = group ?? Definition.Layers;
        if (_conditional != null) return _conditional.Transform(input, count, position, sequence!, ct);
        if (lengths != null && (_stateBlocks != null || _shape.Delta is { Streams: not null } or { Index: not null } ||
            _shape.Delta is { } delta &&
                delta.Pattern.AsSpan(Definition.Layers.Start, Definition.Layers.Count).Contains('r') ||
            ExtendedRotation(count, lengths)))
        {
            // Recurrent state and the choice of frequency table belong to each sequence.
            return TransformSegments(input, lengths, (segment, length, offset) =>
                Transform(segment, length, 0, null, ct, group: layers, lookups: lookups with { Start = offset }));
        }
        if (_stateBlocks != null)
        {
            var current = input;
            for (int layer = layers.Start; layer < layers.End; layer++)
            {
                ct.ThrowIfCancellationRequested();
                int index = layer - Definition.Layers.Start;
                var next = _stateBlocks[index].Forward(current, sequence?.Cache[index], ct);
                if (layer > layers.Start) current.Dispose();
                current = next;
            }
            return layers.End == _shape.Layers && sequence == null ? FinalNorm(current, ct) : current;
        }
        if (_hybrid != null || _gated != null)
        {
            var transformed = _hybrid != null
                ? _hybrid.Transform(input, layers, position, sequence?.Hybrid, ct, lengths: lengths)
                : _gated!.Transform(input, layers, position, sequence?.Cache, ct, lengths);
            return layers.End == _shape.Layers && sequence == null ? FinalNorm(transformed, ct) : transformed;
        }
        bool extended = sequence?.ExtendedContext ?? ExtendedRotation(count, lengths);
        var frequencies = RotationFrequencies(extended);
        RotaryTable? full = null, sliding = null;
        var scale = _shape.Scaling?.AttentionScale ?? 1;
        bool paged = Definition.Workload.AttentionPageTokens > 0 && sequence != null;
        if (sequence?.Latent is { } latent)
        {
            var rotation = new RotaryTable(frequencies, input, position, count, scale: scale, paged: paged,
                coordinates: coordinates, axes: _shape.Axes);
            return latent.Transform(input, rotation, sequence.Cache, _blocks, _weights, position, ct);
        }
        var hidden = input;
        if (layers.Start == 0 && _shape.Delta?.Streams is { } streams) hidden = input.repeat(1, streams.Count);
        if (layers.Start == 0 && _shape.Absolute != null)
            hidden = AddAbsolutePositions(input, position, count, lengths, ct);
        for (var layer = layers.Start; layer < layers.End; layer++)
        {
            ct.ThrowIfCancellationRequested();
            int i = layer - Definition.Layers.Start;
            int window = _shape.WindowFor(layer);
            var rotation = _shape.Delta?.Recurrent(layer) == true ? null : window > 0
                ? sliding ??= Rotation(frequencies, input, position, count, lengths, window, paged, coordinates)
                : full ??= Rotation(frequencies, input, position, count, lengths, 0, paged, coordinates);
            var next = _blocks[i].Forward(hidden, rotation, sequence?.Cache[i], position, count, ct,
                lookups.ForLayer(layer, count));
            if (layer > layers.Start) hidden.Dispose();
            hidden = next;
        }
        return layers.End == _shape.Layers && sequence == null
            ? FinalNorm(hidden, ct) : hidden;
    }

    private bool ExtendedRotation(int count, int[]? lengths) => _shape.Scaling is { Adaptive: true } scaling &&
        (lengths?.Max() ?? count) > scaling.OriginalContext;

    private static Tensor TransformSegments(Tensor input, int[] lengths, Func<Tensor, int, int, Tensor> transform)
    {
        using var scope = NewDisposeScope();
        var segments = input.split(Array.ConvertAll(lengths, n => (long)n), 0);
        int offset = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            segments[i] = transform(segments[i], lengths[i], offset);
            offset += lengths[i];
        }
        return cat(segments, 0).MoveToOuterDisposeScope();
    }

    private Tensor AddAbsolutePositions(Tensor input, int position, int count, int[]? lengths, CancellationToken ct)
    {
        string table = _shape.Absolute!.Positions;
        if (lengths == null) return _weights.AddPositions(input, table, position, ct);
        var ids = new int[count];
        int index = 0;
        foreach (int length in lengths)
            for (int j = 0; j < length; j++) ids[index++] = j;
        var positions = _weights.Lookup(table, ids, ct) ?? _weights[table].index_select(0, TokenTensor(ids));
        return input + positions;
    }

    private float[] RotationFrequencies(bool extended)
    {
        if (_shape.Residuals is { } residual && _shape.SlidingWindow > 0)
            _slidingFrequencies ??= RotaryTable.Frequencies(_shape with
                { Theta = residual.LocalTheta, Scaling = residual.LocalScaling });
        return extended
            ? _extendedFrequencies ??= RotaryTable.Frequencies(_shape, true, _factorTables)
            : _rotaryFrequencies ??= _shape.Absolute == null ? RotaryTable.Frequencies(_shape, false, _factorTables) : [];
    }

    private RotaryTable Rotation(float[] frequencies, Tensor input, int position, int count,
        int[]? lengths, int window, bool paged, int[]? coordinates)
    {
        var local = window > 0 ? _slidingFrequencies : null;
        var scale = local == null ? _shape.Scaling?.AttentionScale : _shape.Residuals?.LocalScaling?.AttentionScale;
        return new(local ?? frequencies, input, position, count, lengths, window, scale ?? 1,
            cachedPrefix: window > 0 ? Math.Min(position, window - 1) : null,
            paged: paged, coordinates: coordinates, axes: _shape.Axes);
    }

    private Tensor LoadInput(DecoderRequest request, out int count, CancellationToken ct = default)
    {
        if (Definition.First)
        {
            if (request.Tokens is not { Length: > 0 } ids || request.Activations is not null)
                throw new InvalidDataException("First stage requires token ids.");
            ValidateTokens(ids);
            count = ids.Length;
            if (_shape.Hybrid?.Feedback != null)
            {
                if (_feedback == null) throw new InvalidOperationException("Missing codebook predictor.");
                if (_feedback.Input(request, ct) is { } next) return next;
            }
            var input = _weights.InputRows(ids, ct) ?? _weights[WeightLayout.Tokens(_shape)].index_select(0, TokenTensor(ids));
            input = _gated?.NormalizeEmbedding(input) ?? input;
            if (_shape.Residuals is { } residual) input.mul_(residual.EmbeddingScale);
            if (Definition.Workload.LeaderMediaFileBytes > 0 && _conditional == null)
            {
                if (_media == null) throw new InvalidOperationException("Missing projected media source.");
                _media.Apply(request, input, ct);
            }
            return input;
        }
        if (request.Tokens is not null || request.Activations is not { Length: > 0 } data)
            throw new InvalidDataException("Expected hidden states.");
        count = data.Length / _shape.StateWidth;
        return Import(data, count, _shape.StateWidth);
    }

    private void ValidateTokens(int[] ids)
    {
        if (ids.Length > Definition.Workload.ChunkTokens || ids.Any(id => (uint)id >= (uint)_shape.Vocabulary))
            throw new InvalidDataException("Invalid token sequence.");
    }

    private Tensor TokenTensor(int[] ids)
    {
        var native = empty(ids.Length, ScalarType.Int64, CPU);
        var values = MemoryMarshal.Cast<byte, long>(native.bytes);
        for (int i = 0; i < ids.Length; i++) values[i] = ids[i];
        return _device.type == DeviceType.CPU ? native : native.to(_device);
    }

    private Tensor Import(float[]? data, int count) => Import(data, count, _shape.Width);

    private Tensor Import(float[]? data, int count, int width)
    {
        if (data is null || count <= 0 || count > Definition.Workload.ChunkTokens ||
            data.Length != (long)count * width || data.Any(x => !float.IsFinite(x)))
            throw new InvalidDataException("Invalid or non-finite hidden state.");
        // The sender can reuse its array as soon as the reply arrives. Copy once into owned native
        // memory so an outstanding backward graph never pins or aliases the incoming buffer.
        var native = empty(count, width, ScalarType.Float32, CPU);
        data.AsSpan().CopyTo(MemoryMarshal.Cast<byte, float>(native.bytes));
        var dtype = Definition.Workload.WeightBytes == 4 || _shape.StateSpace?.FloatResidual == true
            ? ScalarType.Float32 : ScalarType.BFloat16;
        return _device.type == DeviceType.CPU && dtype == ScalarType.Float32 ? native : native.to(dtype, _device);
    }

    private static float[] Export(Tensor value)
    {
        if (value.is_cpu() && value.dtype == ScalarType.Float32 && value.is_contiguous())
            return MemoryMarshal.Cast<byte, float>(value.bytes).ToArray();
        using var local = NewDisposeScope();
        var cpu = value.detach().to(ScalarType.Float32, CPU).contiguous();
        return MemoryMarshal.Cast<byte, float>(cpu.bytes).ToArray();
    }


    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            DiscardTraining();
            foreach (var state in _sequences.Values) state.Dispose();
            _sequences.Clear();
            _attentionWorkspace?.Dispose();
            _adapters.Dispose();
            _matrix?.Dispose();
            _weights.Dispose();
        }
        finally { _gate.Release(); }
    }
}
