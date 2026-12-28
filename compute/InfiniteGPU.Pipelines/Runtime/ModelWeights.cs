using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Compute.Planning;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>One read-only mapping per shard. Only tensors used by this stage are touched.</summary>
internal sealed partial class ModelWeights(SafeTensorArchive archive, CancellationToken cancellation, string prefix = "",
    AdaptiveMatrix? matrix = null, long streamFromBytes = 0, BlockMatrixIndex? compressed = null,
    bool extendedStreaming = false) : IDisposable, ISequenceWeights
{
    private readonly Dictionary<(string File, ScalarType Type), Tensor> _maps = [];
    // A private mapping on Windows reserves commit for the entire shard. Do not retain it alongside
    // widened weights or open it once per component of a compound checkpoint.
    private readonly HashSet<string> _converted = archive.Tensors.Where(s => s.DType != "F32" || s.Offset % sizeof(float) != 0)
        .Select(s => s.File).ToHashSet(StringComparer.Ordinal);
    private WeightStorage? _storage;
    private WeightStorage Storage => _storage ??= new(archive.Tensors.Where(s =>
        s.Name.StartsWith(prefix, StringComparison.Ordinal) && !Mapped(s) && s.Ggml == null &&
        Compressed.For(s.Name) == null && !Streamed(s)));
    // Even a small FP32 bias would otherwise map the whole file containing its streamed matrix.
    private bool Mapped(WeightSlice slice) => streamFromBytes == 0 && slice.DType == "F32" && slice.Offset % sizeof(float) == 0 &&
        !Sequential && prefix.Length == 0 && !_converted.Contains(slice.File);

    private readonly Dictionary<string, Tensor> _weights = new(StringComparer.Ordinal);

    internal IWeights Source => archive;
    internal WeightSlice Describe(string name) => archive.Resolve(prefix + name);
    private bool Sequential { get; init; }
    internal IFrozenLinearDevice? Projection { get; init; }
    internal Action<WeightSlice>? ObserveRead { get; init; }
    internal ModelWeights Component(string name, bool sequential = false) =>
        new(archive, cancellation, prefix + name + ".", matrix, streamFromBytes, Compressed, extendedStreaming)
            { Sequential = sequential, ObserveRead = ObserveRead, _filters = _filters,
                Projection = sequential ? null : Projection };
    // Keep absolute names for operators shared with the one-stage implementation. Timing
    // decisions are safe to reuse, but the groups themselves own views of the current layer.
    internal ModelWeights Section(Predicate<string> include) =>
        new(archive.Select(include), cancellation, prefix, matrix, streamFromBytes, Compressed, extendedStreaming)
            { Sequential = true, Fusion = Fusion, ObserveRead = ObserveRead, _filters = _filters };
    internal ModelWeights Section(string root) => Section(name => name.StartsWith(root, StringComparison.Ordinal));
    public bool Has(string key) => archive.Contains(prefix + key);
    public IEnumerable<string> Names => archive.Tensors.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal))
        .Select(t => t.Name[prefix.Length..]);
    public Tensor? Optional(string name) => Has(name) ? this[name] : null;
    public Tensor this[string name] => Cached(name, () => Read(Describe(name)));

    public Tensor Cached(string key, Func<Tensor> factory)
    {
        if (_weights.TryGetValue(key, out var tensor)) return tensor;
        cancellation.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        tensor = factory().DetachFromDisposeScope();
        _weights.Add(key, tensor);
        return tensor;
    }

    private Tensor Read(WeightSlice slice, Tensor? destination = null)
    {
        if (Streamed(slice)) throw new InvalidDataException("A streamed matrix requires a row operation.");
        if (slice.Ggml != null || BlockMatrixIndex.PackedRow(slice))
            return ReadTable(slice, destination);
        var (type, width) = slice.DType switch
        {
            "F32" => (ScalarType.Float32, 4),
            "BF16" => (ScalarType.BFloat16, 2),
            "F16" => (ScalarType.Float16, 2),
            "F64" => (ScalarType.Float64, 8),
            "I64" => (ScalarType.Int64, 8),
            "I32" => (ScalarType.Int32, 4),
            "I8" => (ScalarType.Int8, 1),
            "U8" => (ScalarType.Byte, 1),
            _ => throw new NotSupportedException($"Unsupported tensor type {slice.DType}.")
        };
        long elements = 1;
        foreach (long d in slice.Dimensions) elements = checked(elements * d);
        if (checked(elements * width) != slice.Length) throw new InvalidDataException("Invalid tensor shape.");
        ObserveRead?.Invoke(slice);

        if (destination is null && Mapped(slice))
        {
            var key = (slice.File, type);
            if (!_maps.TryGetValue(key, out var map))
            {
                var length = new FileInfo(slice.File).Length;
                map = from_file(slice.File, shared: false, size: length / width, dtype: type, device: CPU);
                _maps.Add(key, map.DetachFromDisposeScope());
            }
            return map.narrow(0, slice.Offset / width, elements).view(slice.Dimensions);
        }
        // Widen in tiles. A BF16 vocabulary may exceed the size of a managed array.
        var flat = destination ?? Storage.Reserve(elements);
        using var file = File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        long step = Math.Min(elements, PipelinePlanner.ConversionBufferBytes / width);
        using var buffer = type == ScalarType.Float32 ? null : Storage.Tile(type, width, elements);
        for (long offset = 0; offset < elements; offset += step)
        {
            cancellation.ThrowIfCancellationRequested();
            long count = Math.Min(elements - offset, step);
            using var target = flat.narrow(0, offset, count);
            using var source = buffer?.narrow(0, 0, count);
            var remaining = (source ?? target).bytes;
            long position = checked(slice.Offset + offset * width);
            while (!remaining.IsEmpty)
            {
                int read = RandomAccess.Read(file, remaining, position);
                if (read == 0) throw new EndOfStreamException();
                remaining = remaining[read..];
                position += read;
            }
            if (source is not null) target.copy_(source);
        }
        return flat.view(slice.Dimensions);
    }

    public Tensor Linear(Tensor input, string prefix) => Project(input, prefix);

    internal Tensor Linear(Tensor input, Tensor weight, Tensor? bias = null) =>
        matrix?.Linear(input, weight, bias) ?? nn.functional.linear(input, weight, bias);

    // Only the stage's immutable matrices may be retained by the accelerator. Row views,
    // streaming sections and temporary combinations keep their independent lifetimes.
    private Tensor ProjectResident(Tensor input, Tensor weight, Tensor? bias)
    {
        if (Projection == null || input.dim() < 2 || weight.dim() != 2 || weight.size(1) <= 0 ||
            input.size(-1) != weight.size(1) || !input.is_contiguous() ||
            bias is not null && (bias.dim() != 1 || bias.size(0) != weight.size(0) || bias.dtype != input.dtype))
            return Linear(input, weight, bias);
        if (input.dim() == 2) return FrozenLinear.Project(input, weight, bias, Projection);
        using var scope = NewDisposeScope();
        var flat = input.view(-1, weight.size(1));
        var output = FrozenLinear.Project(flat, weight, bias, Projection);
        var shape = input.shape;
        shape[^1] = weight.size(0);
        return output.view(shape).MoveToOuterDisposeScope();
    }

    public Tensor Norm(Tensor input, string prefix, double epsilon)
    {
        var scale = this[prefix + ".weight"];
        return nn.functional.layer_norm(input, scale.shape, scale, Optional(prefix + ".bias"), epsilon);
    }

    public void Dispose() => ReleaseBuffers();

    // The following decoder opens its own mapped tensor views. A visual encoder is no longer needed
    // once the projected prompt exists. Releasing it now avoids two private mappings of the same shard.
    internal void ReleaseBuffers()
    {
        // A selected Winograd transform retains views of the original storage. A scope
        // charged independently by the planner must release those views with its weights.
        if (Sequential) matrix?.ClearCache();
        foreach (var reader in _rows.Values) reader.Dispose();
        _rows.Clear();
        foreach (var group in _groups.Values) group?.Dispose();
        _groups.Clear();
        foreach (var weight in _weights.Values) weight.Dispose();
        foreach (var map in _maps.Values) map.Dispose();
        _storage?.Dispose();
        _storage = null;
        _maps.Clear();
        _weights.Clear();
    }
}
