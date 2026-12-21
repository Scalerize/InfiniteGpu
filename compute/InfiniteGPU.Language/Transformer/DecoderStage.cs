using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>A single model-parallel stage, with a bounded set of sequence caches and one synchronous training step.</summary>
public sealed partial class DecoderStage : IDecoderStage
{
    private readonly StageWeights _weights;
    private readonly DecoderBlock[] _blocks;
    private readonly AdapterSet _adapters;
    private readonly TransformerShape _shape;
    private readonly Device _device;
    private readonly IFrozenLinearDevice? _deviceExtension;
    private readonly Dictionary<Guid, SequenceState> _sequences = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid? _training;
    private bool _disposed;
    private int _version;
    private float[]? _rotaryFrequencies;

    public StageDefinition Definition { get; }
    public int MappedFiles => _weights.MappingCount;

    public DecoderStage(StageDefinition definition, IWeights weights, long budgetBytes, Device? device = null,
        CancellationToken ct = default, IFrozenLinearDevice? deviceExtension = null)
    {
        definition.Validate(budgetBytes);
        Definition = definition;
        _shape = definition.Config.Shape;
        _device = device ?? CPU;
        _deviceExtension = deviceExtension;
        _weights = new StageWeights(weights, definition, _device, ct);
        _adapters = new AdapterSet(definition.Workload.AdapterRank, _device);
        try
        {
            _blocks = Enumerable.Range(definition.Layers.Start, definition.Layers.Count)
                .Select(i => new DecoderBlock(_weights, _shape, i, _adapters, _deviceExtension)).ToArray();
        }
        catch
        {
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

    private DecoderReply Run(DecoderRequest request, CancellationToken ct)
    {
        if (request.Session == Guid.Empty) throw new ArgumentException("Session id is required.");
        request.ValidatePacking();
        if (request.Op == DecoderOp.Release)
        {
            if (_sequences.Remove(request.Session, out var state)) state.Dispose();
            return new(_version);
        }
        if (request.Op == DecoderOp.Abort)
        {
            if (_training == request.Session) DiscardTraining();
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
        if (request.Op is DecoderOp.Decode or DecoderOp.Project)
        {
            if (_training.HasValue) throw new InvalidOperationException("Training transaction is pending.");
            // A trainable stage may lazily materialize weights during a validation pass.
            // Keep those tensors usable by the next autograd graph.
            using var disabled = Definition.Workload.Training ? no_grad() : inference_mode();
            return request.Op == DecoderOp.Project ? Project(request) : Decode(request, ct);
        }
        if (!Definition.Workload.Training || _sequences.Count > 0)
            throw new InvalidOperationException("Expected an idle trainable stage.");
        if (request.Op == DecoderOp.Snapshot && !_training.HasValue)
            return new(_version, Checkpoint: _adapters.Snapshot());

        return Train(request, ct);
    }

    private Tensor Projection => _weights[_shape.Tied ? WeightLayout.Embedding : WeightLayout.Output];

    private DecoderReply Decode(DecoderRequest request, CancellationToken ct)
    {
        int context = Definition.Workload.ContextTokens;
        if (request.Position < 0 || request.Position >= context)
            throw new InvalidDataException("Context size exceeded.");
        if (_sequences.TryGetValue(request.Session, out var state))
        {
            if (state.Length != request.Position) throw new InvalidOperationException("Out-of-order decoder chunk.");
        }
        else if (request.Position != 0 || _sequences.Count >= Definition.Workload.ConcurrentSequences)
            throw new InvalidOperationException("Sequence is unavailable or capacity is exhausted.");

        // Reject stale offsets before reading any embedding rows or copying a hidden state.
        var input = LoadInput(request, out var count);
        if (request.Position > context - count) throw new InvalidDataException("Context size exceeded.");
        if (state == null)
        {
            state = new SequenceState(_shape, Definition.Layers, context);
            _sequences.Add(request.Session, state);
        }
        try
        {
            var result = Transform(input, count, request.Position, state, ct);
            ct.ThrowIfCancellationRequested();
            state.Length += count;
            if (!Definition.Last) return new(_version, Export(result));
            if (request.SkipProjection) return new(_version);
            var last = DecoderBlock.Normalize(result.narrow(0, count - 1, 1),
                _weights[WeightLayout.Normalization], _shape.Epsilon);
            return Definition.Projects ? SelectToken(last) : new(_version, Export(last));
        }
        catch
        {
            // Some layers may have appended a partial chunk. The transport may already be gone,
            // so release local state here as well as accepting a later idempotent Release.
            _sequences.Remove(request.Session);
            state.Dispose();
            throw;
        }
    }

    private DecoderReply Project(DecoderRequest request)
    {
        if (!Definition.Projects || Definition.Last || !_sequences.TryGetValue(request.Session, out var state)
            || request.Position != state.Length)
            throw new InvalidOperationException("Invalid output projection.");
        return SelectToken(Import(request.Activations, 1));
    }

    private DecoderReply SelectToken(Tensor features)
    {
        var (maximum, index) = FrozenLinear.Project(features, Projection, null, _deviceExtension).view(-1).max(0);
        var best = checked((int)index.item<long>());
        var score = maximum.to_type(ScalarType.Float32).item<float>();
        if (!float.IsFinite(score)) throw new ArithmeticException("Invalid token score.");
        return new(_version, TokenId: best, Score: score);
    }

    private Tensor Transform(Tensor input, int count, int position, SequenceState? sequence, CancellationToken ct,
        int[]? lengths = null)
    {
        _rotaryFrequencies ??= RotaryTable.Frequencies(_shape);
        var rotation = new RotaryTable(_rotaryFrequencies, input, position, count, lengths);
        var hidden = input;
        for (var i = 0; i < _blocks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var next = _blocks[i].Forward(hidden, rotation, sequence?.Cache[i], position, count, ct);
            if (i > 0) hidden.Dispose();
            hidden = next;
        }
        return Definition.Last && sequence == null
            ? DecoderBlock.Normalize(hidden, _weights[WeightLayout.Normalization], _shape.Epsilon) : hidden;
    }

    private Tensor LoadInput(DecoderRequest request, out int count)
    {
        if (Definition.First)
        {
            if (request.Tokens is not { Length: > 0 } ids || request.Activations is not null)
                throw new InvalidDataException("First stage requires token ids.");
            ValidateTokens(ids);
            count = ids.Length;
            return _weights.InputRows(ids) ?? _weights[WeightLayout.Embedding].index_select(0, TokenTensor(ids));
        }
        if (request.Tokens is not null || request.Activations is not { Length: > 0 } data)
            throw new InvalidDataException("Expected hidden states.");
        count = data.Length / _shape.Width;
        return Import(data, count);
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

    private Tensor Import(float[]? data, int count)
    {
        if (data is null || count <= 0 || count > Definition.Workload.ChunkTokens ||
            data.Length != (long)count * _shape.Width || data.Any(x => !float.IsFinite(x)))
            throw new InvalidDataException("Invalid or non-finite hidden state.");
        // The sender can reuse its array as soon as the reply arrives. Copy once into owned native
        // memory so an outstanding backward graph never pins or aliases the incoming buffer.
        var native = empty(count, _shape.Width, ScalarType.Float32, CPU);
        data.AsSpan().CopyTo(MemoryMarshal.Cast<byte, float>(native.bytes));
        var dtype = Definition.Workload.WeightBytes == 4 ? ScalarType.Float32 : ScalarType.BFloat16;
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
            _adapters.Dispose();
            _weights.Dispose();
        }
        finally { _gate.Release(); }
    }
}
