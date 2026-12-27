using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Frozen tensor slices. A disk-only lookup table is never promoted into a full embedding matrix.</summary>
internal sealed partial class StageWeights : IDisposable
{
    private readonly Dictionary<string, Tensor> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, ScalarType Type), Tensor> _maps = [];
    private readonly Device _device;
    private readonly ScalarType _target;
    private readonly string _tokens;
    public Tensor this[string name] => _values[name];
    internal Tensor? Optional(string name) => _values.GetValueOrDefault(name);
    internal FrozenMatrix.GradientStep? Gradient { get; }
    internal int DeltaSegment { get; }
    internal int StateSegment { get; }
    internal TransformerShape LocalShape { get; }
    internal bool TensorFollower { get; }
    internal bool AdjacentRotary { get; }

    public StageWeights(IWeights source, StageDefinition definition, Device device, CancellationToken ct,
        bool deviceExtension = false, bool blocksOnly = false)
    {
        _device = device;
        if (definition.Workload.Training && definition.Config.Shape.Delta is { } delta)
            DeltaSegment = delta.Replay(definition.Workload.ChunkTokens, definition.Layers,
                PipelinePlanner.CheckpointLayers(definition.Config.Shape, definition.Workload, definition.Layers)).Segment;
        if (definition.Workload.Training && definition.Config.StateSpace != null)
            StateSegment = RecurrentCheckpoints.Layout(definition.Workload.ChunkTokens,
                PipelinePlanner.CheckpointLayers(definition.Config.Shape, definition.Workload, definition.Layers)).Segment;
        if (definition.Workload.Training && (DeltaSegment > 0 || StateSegment > 0 || definition.Workload.StreamWeights ||
            definition.Config.ProjectionStorage != null || definition.Config.Hybrid?.Compressed == true))
            Gradient = new();
        _target = definition.Workload.WeightBytes == 4 ? ScalarType.Float32 : ScalarType.BFloat16;
        try
        {
            var shape = definition.Config.Shape;
            LocalShape = definition.Layers.Slice?.Local(shape) ?? shape;
            TensorFollower = definition.Layers.Slice is { Index: > 0 };
            AdjacentRotary = shape.Storage?.AdjacentRotary == true;
            var workspace = device.type == DeviceType.CPU && !deviceExtension
                ? GgmlProjectionWorkspace.Create(shape, definition.Workload) : null;
            _tokens = WeightLayout.Tokens(shape);
            var retained = definition.Layers.SliceRetention ?? definition.Workload.ResidentProjections;
            if (retained is { ExpertReaders: true } && !definition.Workload.Training)
            {
                _heldExperts = new(StringComparer.Ordinal);
                _expertShards = new(ProjectionRetention.ReaderSlots(shape, definition.Layers));
            }
            string block = shape.LayerPrefix;
            string head = shape.Tied ? _tokens : shape.HeadName;
            var selection = WeightLayout.ForStage(shape, definition.Layers, definition.Workload.ReturnToEmbedding);
            if (blocksOnly)
            {
                // In a feature tower the token lookup and the first decoder block
                // can be assigned to different workers. Never reopen the lookup.
                bool recurrent = shape.Delta != null && definition.Layers.End < shape.Layers;
                bool normalized = shape.Residuals != null && shape.Tied;
                if (!recurrent && !normalized || definition.Workload.Training || definition.Layers.Slice != null)
                    throw new InvalidDataException("Unsupported feature extraction stage.");
                selection = selection.Where(t => t.Name != _tokens);
            }
            var shapes = selection.ToArray();
            var phases = source as PhasedWeights;
            if (definition.Workload.PhaseWeights != (phases != null))
                throw new InvalidDataException("The decoder storage mode does not match the assigned stage.");
            var compressed = definition.Config.ProjectionStorage == null && shape.Hybrid?.Compressed != true ? null :
                new BlockMatrixIndex(shapes.Where(s => phases?.Deferred(s.Name) != true)
                    .Select(s => source.Resolve(s.Name)).ToArray());
            // Windows charges a private mapping for the complete file, even when only a small
            // convolution or norm is used. Mapping is safe only when that storage is budgeted here.
            var feedback = shape.Hybrid?.Feedback;
            var tiedPart = shape.Tied && definition.First && definition.Layers.Slice is { TokenCount: > 0 } local
                ? local : null;
            bool lookupEmbedding = definition.First &&
                (feedback != null || !definition.Config.TieWordEmbeddings || !definition.Projects || tiedPart != null);
            string? codes = feedback != null ? feedback.Prefix + "codebook_embedding.weight" : null;
            bool mapFile = !definition.Workload.StreamWeights && compressed == null &&
                (!OperatingSystem.IsWindows() || !lookupEmbedding && shape.Delta == null && shape.StateSpace == null &&
                    source is SafeTensorArchive archive && archive.Tensors.Count == shapes.Length &&
                    archive.Tensors.All(t => t.DType == (_target == ScalarType.Float32 ? "F32" : "BF16") &&
                        t.Offset % definition.Workload.WeightBytes == 0));
            foreach (var expected in shapes)
            {
                ct.ThrowIfCancellationRequested();
                if (phases != null && phases.Deferred(expected.Name))
                {
                    if (expected.Auxiliary) continue;
                    if (shape.Experts != null && expected.Name.Contains(".experts.", StringComparison.Ordinal))
                        _expertFiles.Add(expected.Packing?.LogicalName(expected.Name) ?? expected.Name, new(expected, phases));
                    else if (phases.Projection(expected, expected.Name == _tokens && lookupEmbedding ? null : workspace) is { } reader)
                        _readers.Add(expected.Packing?.LogicalName(expected.Name) ?? expected.Name, reader);
                    continue;
                }
                var slice = source.Resolve(expected.Name);
                slice.Validate(expected);
                if (expected.StorageType == "I64")
                {
                    using var coefficients = File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                    using var values = NewDisposeScope();
                    var integers = empty(expected.Dimensions, ScalarType.Int64, CPU);
                    TensorFile.ReadExactly(coefficients, integers.bytes, slice.Offset);
                    _values.Add(expected.Name, integers.DetachFromDisposeScope());
                    continue;
                }
                bool expert = shape.Experts != null && slice.Name.Contains(".experts.", StringComparison.Ordinal);
                if (expected.Auxiliary) continue;
                string key = expected.Packing?.LogicalName(expected.Name) ?? expected.Name;
                bool lookupOnly = key == _tokens && lookupEmbedding || key == codes ||
                    shape.Delta?.Streams?.Lexical != null && PerLayerEmbedding.IsTable(key);
                bool stream = definition.Workload.StreamWeights && (retained == null || !retained.Includes(key, block, head));
                if (expected.Packing is { } format)
                {
                    LoadPacked(expected, format, key, source, definition, expert, lookupOnly || stream, ct);
                    continue;
                }
                if (expert && stream)
                {
                    _expertFiles.Add(slice.Name, new(slice, expected.Encoding, _expertShards));
                    continue;
                }
                if (OpenCompressed(compressed, slice)) continue;
                if (expected.Encoding is { } encoding && slice.DType == "U8")
                {
                    if (expert && slice.Dimensions is [var count, var rows, var stride])
                        slice = slice with { Dimensions = [checked(count * rows), stride] };
                    var matrix = new GgufMatrixRows(slice, encoding, lookupOnly ? null : workspace);
                    if (lookupOnly || stream) _readers.Add(slice.Name, matrix);
                    else
                    {
                        using (matrix) Materialize(matrix, definition, slice.Name, ct);
                    }
                    continue;
                }
                if (lookupOnly || stream && expected.Dimensions.Length == 2 &&
                    !shape.IsStaticTable(expected.Name) && !expected.Name.EndsWith(".conv1d.weight", StringComparison.Ordinal))
                {
                    _readers.Add(slice.Name, new DenseMatrixRows(slice));
                    continue;
                }
                using var scope = NewDisposeScope();
                var dtype = TypeOf(slice);
                bool raw = shape.Delta is { RawParameters: true };
                bool offsetNorms = shape.Delta is { RawParameters: true, ChannelsLast: false } || shape.Residuals?.UnitOffset == true;
                bool unitOffset = offsetNorms && (slice.Name == shape.LayerRoot + "norm.weight" ||
                    slice.Name.EndsWith("layernorm.weight", StringComparison.Ordinal) ||
                    slice.Name.EndsWith(".q_norm.weight", StringComparison.Ordinal) ||
                    slice.Name.EndsWith(".k_norm.weight", StringComparison.Ordinal) ||
                    shape.Delta?.Streams != null && (slice.Name.EndsWith(".hc_norm.weight", StringComparison.Ordinal) ||
                        slice.Name.EndsWith(".ple.norm_key.weight", StringComparison.Ordinal) ||
                        slice.Name.EndsWith(".ple.norm_query.weight", StringComparison.Ordinal) ||
                        slice.Name.EndsWith(".ple.norm_conv.weight", StringComparison.Ordinal)));
                bool decay = (raw || shape.StateSpace != null) && slice.Name.EndsWith(".A_log", StringComparison.Ordinal);
                var target = decay && shape.StateSpace != null ||
                    slice.Name.EndsWith(".e_score_correction_bias", StringComparison.Ordinal)
                    ? ScalarType.Float32 : _target;
                bool canMap = mapFile && !unitOffset && !decay && device.type == DeviceType.CPU && target == dtype &&
                    slice.Length >= 64 * 1024 && slice.Offset >= 0 && slice.Offset % definition.Workload.WeightBytes == 0;
                var packed = compressed == null ? PackedDestination(definition, expected.Name, canMap) : null;
                if (packed is null && canMap && TryMap(slice, expected, dtype)) continue;
                var flat = packed ?? CpuStorage.Parameter([expected.Elements], target, device);
                using var handle = File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                var elementBytes = slice.Length / expected.Elements;
                long tile = Math.Min(expected.Elements, PipelinePlanner.ConversionBufferBytes / elementBytes);
                // At most one input tile while widening F16/BF16, even for the vocabulary.
                // Copy directly into CPU weights when no conversion is needed.
                using var buffer = device.type == DeviceType.CPU && target == dtype
                    ? null : empty(tile, dtype, device: CPU);
                for (long offset = 0; offset < expected.Elements;)
                {
                    ct.ThrowIfCancellationRequested();
                    var size = Math.Min(tile, expected.Elements - offset);
                    using var part = flat.narrow(0, offset, size);
                    using var input = buffer?.narrow(0, 0, size);
                    TensorFile.ReadExactly(handle, (input ?? part).bytes, checked(slice.Offset + offset * elementBytes));
                    if (input is not null) part.copy_(input);
                    offset += size;
                }
                // These two raw parameterizations become the same immutable operator coefficients as GGUF.
                if (unitOffset) flat.add_(1);
                if (decay) flat.exp_().neg_();
                var value = flat.view(expected.Dimensions);
                _values.Add(expected.Name, value.DetachFromDisposeScope());
            }
            // Prompt lookup stays private and can address the entire file. When the tied
            // classifier is resident, materialize only the assigned vocabulary interval.
            if (tiedPart != null && (!definition.Workload.StreamWeights || retained?.Head == true))
                Materialize(_readers[_tokens], definition, _tokens, ct, tiedPart.FirstToken, tiedPart.TokenCount);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static ScalarType TypeOf(WeightSlice slice) => slice.DType switch
    {
        "F16" => ScalarType.Float16,
        "BF16" => ScalarType.BFloat16,
        "F32" => ScalarType.Float32,
        _ => throw new NotSupportedException("Unsupported model tensor type.")
    };

    // Native-precision CPU tensors use private file mappings. Model data cannot be modified by the optimizer.
    // Local multi-tensor shards share one mapping. Providers store one file per digest.
    private bool TryMap(WeightSlice slice, TensorShape expected, ScalarType type)
    {
        long elementSize = slice.Length / expected.Elements;
        var key = (slice.File, type);
        if (!_maps.TryGetValue(key, out var file))
        {
            long bytes = new FileInfo(slice.File).Length;
            if (slice.Offset > bytes - slice.Length) throw new EndOfStreamException("Truncated model tensor.");
            try
            {
                file = from_file(slice.File, shared: false, size: bytes / elementSize, dtype: type, device: CPU);
                _maps.Add(key, file.DetachFromDisposeScope());
            }
            catch (Exception e) when (e is NotSupportedException or EntryPointNotFoundException or
                System.Runtime.InteropServices.ExternalException or IOException) { return false; }
        }
        var value = file.narrow(0, slice.Offset / elementSize, expected.Elements).view(expected.Dimensions);
        _values.Add(expected.Name, value.DetachFromDisposeScope());
        return true;
    }

    internal Tensor? InputRows(int[] tokens, CancellationToken ct = default) => Lookup(_tokens, tokens, ct);

    internal Tensor? Lookup(string key, int[] indices, CancellationToken ct) =>
        _readers.TryGetValue(key, out var matrix) ? TiledLinear.Lookup(matrix, indices, ct).to(_target, _device) : null;

    internal Tensor AddPositions(Tensor input, string key, int first, CancellationToken ct)
    {
        PositionTable table = _readers.TryGetValue(key, out var rows) ? new(rows) : new(this[key]);
        return table.Add(input, first, ct);
    }

    internal FrozenMatrix Projection(string key, bool transpose = false) =>
        _readers.TryGetValue(key, out var source) ? new(source, transpose, Gradient) :
            new(transpose ? Transposed(key) : this[key], Calibration(key));

    // Some archives store dense weights as [input, output]. A strided view avoids a full second copy.
    private Tensor Transposed(string name)
    {
        string key = "$transpose/" + name;
        if (_values.TryGetValue(key, out var matrix)) return matrix;
        matrix = this[name].t().DetachFromDisposeScope();
        _values.Add(key, matrix);
        return matrix;
    }

    internal int MappingCount => _maps.Count;

    public void Dispose()
    {
        _groups.Clear();
        _choices.Clear();
        foreach (var tensor in _readers.Values) tensor.Dispose();
        _readers.Clear();
        _calibrations.Clear();
        if (_heldExperts != null)
        {
            foreach (var reader in _heldExperts.Values) reader.Dispose();
            _heldExperts.Clear();
        }
        foreach (var file in _expertFiles.Values) file.Dispose();
        _expertFiles.Clear();
        _expertShards?.Dispose();
        foreach (var tensor in _values.Values) tensor.Dispose();
        _values.Clear();
        foreach (var matrix in _packed.Values) matrix.Dispose();
        _packed.Clear();
        foreach (var file in _maps.Values) file.Dispose();
        _maps.Clear();
    }
}
