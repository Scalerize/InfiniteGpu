using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>A rank owns a fixed set of channels across a sequence. Derive the layer from the
/// ordered protocol rather than trusting a layer number from another participant.</summary>
internal sealed class TensorCursor(bool leader, int layers, DecoderOp firstPart, DecoderLoop? loop) : IDisposable
{
    private Tensor? _residual;
    private Tensor? _injection;
    private SelectiveStateBlock.Inputs? _selective;
    internal static DecoderOp FirstPart(bool attention, bool selective) => selective
        ? DecoderOp.TensorStateParameters : attention ? DecoderOp.TensorAttention : DecoderOp.TensorFeedForward;
    internal DecoderOp Next { get; private set; } = leader ? DecoderOp.TensorInput : firstPart;
    internal TensorLayer Step { get; private set; }
    internal int Layer => Step.Index;
    internal int Rows { get; set; }
    internal DecoderOp Contribution { get; private set; }
    internal bool CanProject { get; set; }
    internal LookupBatch Lookups { get; set; }

    internal void Start() => Next = firstPart;

    internal void Projected(SelectiveStateBlock.Inputs inputs, Tensor residual, bool keep)
    {
        _selective = inputs.Retain();
        if (keep) _residual = residual.DetachFromDisposeScope();
        Next = DecoderOp.TensorStateStep;
    }

    internal SelectiveStateBlock.Inputs TakeInputs()
    {
        var inputs = _selective ?? throw new InvalidDataException("Missing selective state inputs.");
        _selective = null;
        return inputs;
    }

    internal void Routed(Tensor residual, bool keep)
    {
        if (keep) _residual ??= residual.DetachFromDisposeScope();
        Next = DecoderOp.TensorFeedForward;
    }

    // The full streams and lexical lookups never leave the input provider. Remote
    // projections see one width-sized mixed activation, including at the first layer.
    internal Tensor PrepareStreams(Tensor state, DecoderBlock block, LayerCache cache, CancellationToken ct)
    {
        var (mixed, residual, injection) = block.SplitStreams(state, Next == DecoderOp.TensorAttention,
            cache, Lookups.ForLayer(Layer, Rows), ct);
        _residual = residual.DetachFromDisposeScope();
        _injection = injection.DetachFromDisposeScope();
        return mixed;
    }

    internal Tensor MergeStreams(Tensor residual, Tensor update)
    {
        using var injection = _injection ?? throw new InvalidDataException("Missing residual stream weights.");
        _injection = null;
        return ResidualMixer.Merge(residual, update, injection);
    }

    internal void Keep(Tensor input)
    {
        // TensorRoute already saved the pre-normalization residual for a sparse FFN.
        _residual ??= input.DetachFromDisposeScope();
        Contribution = Next;
        Next = DecoderOp.TensorResidual;
    }

    internal Tensor TakeResidual()
    {
        var residual = _residual ?? throw new InvalidDataException("Missing tensor residual.");
        _residual = null;
        return residual;
    }

    internal void CompletePart(SequenceState state, DecoderOp phase, bool routed)
    {
        if (phase == DecoderOp.TensorAttention && state.Encoder != null) Next = DecoderOp.TensorCrossAttention;
        else if (phase is not (DecoderOp.TensorFeedForward or DecoderOp.TensorStateStep))
            Next = leader && routed ? DecoderOp.TensorRoute : DecoderOp.TensorFeedForward;
        else
        {
            Step = Step.Next(loop);
            if (loop != null && Layer == loop.End) state.Latent?.Finish();
            if (Layer < layers) Start();
            else if (leader) Next = DecoderOp.TensorOutput;
            else CompleteChunk(state);
        }
    }

    internal void CompleteChunk(SequenceState state)
    {
        state.Hybrid?.Advance(Rows);
        state.Length = checked(state.Length + Rows);
        Step = default;
        Rows = 0;
        Lookups = default;
        CanProject = !leader;
        Next = leader ? DecoderOp.TensorInput : firstPart;
    }

    public void Dispose()
    {
        _residual?.Dispose();
        _injection?.Dispose();
        _selective?.Dispose();
    }
}

public sealed partial class DecoderStage
{
    private DecoderReply TensorStep(DecoderRequest request, CancellationToken ct)
    {
        bool input = request.Op == DecoderOp.TensorInput;
        if (request.Checkpoint != null || request.StepSize != 0 ||
            request.SequenceLengths != null || request.SkipProjection && request.Op != DecoderOp.TensorOutput ||
            (input ? request.Tokens == null || request.Activations != null : request.Tokens != null || request.Activations == null))
            throw new InvalidDataException("Unexpected tensor payload.");
        int context = Definition.Workload.ContextTokens;
        _sequences.TryGetValue(request.Session, out var state);
        if (request.Op == DecoderOp.TensorProject)
        {
            if (Definition.Layers.Slice is not { Index: > 0, TokenCount: > 0 } ||
                state?.Cursor is not { CanProject: true, Rows: 0 } ready ||
                request.Position != state.Length || request.Activations?.Length != _shape.Width)
                throw new InvalidOperationException("Unexpected vocabulary projection.");
            // A prefill may skip the projection. A completed chunk can only be projected
            // once, before the next chunk starts, and never needs the prompt's token IDs.
            ready.CanProject = false;
            return SelectToken(Import(request.Activations, 1), ct, state);
        }
        int width = DecoderPayload.InputWidth(Definition.Config, request.Op);
        bool mixedOutput = request.Op == DecoderOp.TensorOutput && _finalMixer != null;
        int count = input ? request.Tokens!.Length : mixedOutput ? state?.Cursor?.Rows ?? 0 : request.Activations!.Length / width;
        if (count < 1 || count > Definition.Workload.ChunkTokens || request.Position < 0 ||
            request.Position > context - count || !input && request.Activations!.Length != (mixedOutput ? 1L : count) * width)
            throw new InvalidDataException("Invalid tensor chunk.");
        var expected = state?.Cursor?.Next ?? (Definition.First ? DecoderOp.TensorInput :
            TensorCursor.FirstPart(_shape.Heads > 0, _shape.StateSpace != null));
        if (request.Op != expected || request.Position != (state?.Length ?? 0) ||
            state?.Cursor is { Rows: > 0 } previous && previous.Rows != count ||
            state == null && _sequences.Count >= Definition.Workload.EvaluationSlots)
            throw new InvalidOperationException("Unexpected tensor phase, position or sequence.");
        if (_shape.CrossAttention is { } source &&
            (_shape.Heads > 0 && (state == null || state.SourceRows <= 0 ||
                !source.VariableRows && state.SourceRows != source.SourceRows) ||
                count > 1 && request.Position + count > source.PrefixTokens))
            throw new InvalidDataException("Incomplete encoder activation or invalid conditional prefix.");

        int boundary = _shape.Scaling is { Adaptive: true } scaling ? scaling.OriginalContext : int.MaxValue;
        bool extended = request.ExtendedContext || request.Position + count > boundary;
        if (request.Op is DecoderOp.TensorInput or DecoderOp.TensorAttention &&
            (extended && boundary >= context || state != null && state.ExtendedContext != extended))
            throw new InvalidDataException("A frequency change requires a fresh attention cache.");
        ct.ThrowIfCancellationRequested();
        try
        {
            // Media injection binds the grid to this session when the embedding rows are loaded.
            var embedded = input ? LoadInput(request, out _, ct) : null;
            if (state == null)
            {
                state = new SequenceState(_shape, Definition.Layers, Definition.Workload, _scratchDirectory, _attentionWorkspace)
                    { Coordinates = _media?.Coordinates, ExtendedContext = extended };
                _sequences.Add(request.Session, state);
            }
            var cursor = state.Cursor!;
            cursor.CanProject = false;
            cursor.Rows = count;
            if (embedded is not null)
            {
                ObservePrefix(state, request);
                if (_conditional != null) embedded = _conditional.Embed(embedded, request.Position, ct);
                if (_shape.Absolute is { } layout)
                    embedded = _weights.AddPositions(embedded, layout.Positions, request.Position, ct);
                var coordinates = state.Coordinates?.Read(request.Position, count);
                ValidateCoordinates(coordinates, state, request.Position, count);
                cursor.Start();
                if (_shape.Delta?.Streams is { } streams)
                {
                    cursor.Lookups = _lookups?.Receive(request, count).Keep() ?? default;
                    embedded = cursor.PrepareStreams(embedded.repeat(1, streams.Count), _blocks[0], state.Cache[0], ct);
                }
                return new(_version, Export(embedded)) { RotaryPositions = coordinates };
            }
            if (request.Op == DecoderOp.TensorOutput)
            {
                cursor.CompleteChunk(state);
                if (request.SkipProjection) return new(_version);
                var features = mixedOutput ? Import(request.Activations, 1) :
                    FinalNorm(Import(request.Activations, count).narrow(0, count - 1, 1), ct);
                if (_feedback != null)
                {
                    // The coordinator owns both the depth head and the generated code
                    // matrix. Feedback is consumed locally by the next embedding lookup.
                    var project = new DecoderRequest(DecoderOp.Project, request.Session, state.Length, _version);
                    return new(_version, TokenId: _feedback.Project(project, features, ct));
                }
                var best = SelectToken(features, ct, state);
                return Definition.Layers.Slice!.TokenCount > 0 ? best with { Activations = Export(features) } : best;
            }

            var value = Import(request.Activations, count, width);
            int layer = cursor.Layer;
            bool routed = _shape.Experts?.Routed(layer) == true;
            bool localResidual = Definition.First && TensorCalls.LocalResidual(_shape, Definition.Workload);
            if (request.Op == DecoderOp.TensorRoute)
            {
                var (normalized, routes) = _blocks[layer].Route(value, ct);
                cursor.Routed(value, localResidual);
                return new(_version, Export(normalized)) { LookupRows = routes };
            }
            if (request.Op == DecoderOp.TensorResidual)
            {
                using var residual = cursor.TakeResidual();
                bool self = cursor.Contribution == DecoderOp.TensorAttention;
                if (_finalMixer != null)
                {
                    var merged = cursor.MergeStreams(residual, value);
                    cursor.CompletePart(state, cursor.Contribution, routed);
                    var mixed = cursor.Next == DecoderOp.TensorOutput
                        ? FinalNorm(merged.narrow(0, count - 1, 1), ct)
                        : cursor.PrepareStreams(merged, _blocks[cursor.Layer], state.Cache[cursor.Layer], ct);
                    return new(_version, Export(mixed));
                }
                var joined = _stateBlocks != null ? value.add_(residual) :
                    _conditional?.AddResidual(value, residual, layer, cursor.Contribution, ct) ??
                    _hybrid?.AddResidual(value, residual, layer, self) ??
                    _gated?.AddResidual(value, residual, layer, self) ?? _blocks[layer].AddResidual(value, residual, self);
                if (!self && _shape.Latent?.Loop?.End == layer + 1)
                    joined = state.Latent!.Blend(joined);
                cursor.CompletePart(state, cursor.Contribution, routed);
                return new(_version, Export(joined));
            }
            if (request.Op == DecoderOp.TensorAttention)
            {
                ValidateCoordinates(request.RotaryPositions, state, request.Position, count);
                if (request.LookupRows != null && (Definition.First || cursor.Step.Cycle > 0 ||
                    _shape.Latent?.Indexed(layer) != true && _shape.Delta?.Indexed(layer) != true))
                    throw new InvalidDataException("Unexpected attention selections.");
                if (_shape.Latent?.Loop?.Start == layer)
                    state.Latent!.Enter(cursor.Step.Cycle, value, Definition.First ? _weights : null, ct);
            }
            int[]? selected = null;
            Tensor contribution;
            if (_hybrid != null)
                contribution = request.Op == DecoderOp.TensorAttention
                    ? _hybrid.OperatorPart(value, layer, request.Position, state.Hybrid!, ct)
                    : _hybrid.FeedForwardPart(value, layer, ct);
            else if (_stateBlocks != null)
            {
                var block = _stateBlocks[layer];
                if (request.Op == DecoderOp.TensorStateParameters)
                {
                    var parameters = block.Parameters(value, state.Cache[layer], out var saved, ct);
                    cursor.Projected(saved, value, localResidual);
                    return new(_version, Export(parameters));
                }
                using var inputs = cursor.TakeInputs();
                contribution = block.Update(value, inputs, ct);
            }
            else if (_conditional != null)
                contribution = _conditional.Part(value, layer, request.Op, state, request.Position, count, ct);
            else if (request.Op == DecoderOp.TensorAttention)
            {
                var cache = state.Cache[layer];
                if (_gated != null) contribution = _gated.AttentionPart(value, layer, cache, request.Position, count, ct);
                else
                {
                    int index = layer + Definition.Layers.Start;
                    var rotation = _shape.Delta?.Recurrent(index) == true ? null :
                        Rotation(RotationFrequencies(extended), value, request.Position, count, null,
                            _shape.WindowFor(index), Definition.Workload.AttentionPageTokens > 0, request.RotaryPositions);
                    contribution = _blocks[layer].AttentionPart(value, rotation, cache, request.Position, count, state.Latent,
                        Definition.First, request.LookupRows, out selected, ct);
                }
            }
            else
            {
                if (routed) DecoderPayload.ValidateRoutes(_shape.Experts!, count, request.LookupRows);
                else if (request.LookupRows != null) throw new InvalidDataException("Unexpected routing data.");
                contribution = _gated?.FeedForwardPart(value, layer, ct) ??
                    _blocks[layer].FeedForwardPart(value, state.Cache[layer], count, request.LookupRows, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (localResidual)
                cursor.Keep(value);
            else cursor.CompletePart(state, request.Op, routed);
            return new(_version, Export(contribution)) { LookupRows = selected };
        }
        catch
        {
            ReleaseSequence(request.Session);
            throw;
        }
    }
}
