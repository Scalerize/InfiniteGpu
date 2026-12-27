using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Dense logical state for the exporter and exact physical views for the ONNX reader.
/// The directory is built from metadata, never from deserialized Python objects.</summary>
public sealed partial class CaptureStorage
{
    public sealed record Binding(WeightSlice Tensor, int[]? Permutation);

    private readonly Dictionary<string, Binding> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WeightSlice> _logical = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WeightSlice> _physical = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, WeightSlice> Logical => _logical;
    public IReadOnlyDictionary<string, WeightSlice> Physical => _physical;
    public long SourceBytes { get; }
    public long LogicalBytes { get; }
    public long MetadataBytes { get; }
    internal byte[] Header { get; }
    internal GraphStorage? Storage { get; }
    internal GraphAsset AsGraphAsset() => new(SourceBytes, Physical) { Storage = Storage };

    internal CaptureStorage(WeightSlice[] weights, long sourceBytes, long metadataBytes, int maximum,
        GraphStorage? storage = null)
    {
        if (weights.Length is < 1 or > 131072 || sourceBytes < 1 || metadataBytes < 1) throw Invalid();
        SourceBytes = sourceBytes;
        MetadataBytes = metadataBytes;
        // Never deduplicate by position: tied state can use distinct, validated names.
        var sorted = weights.OrderBy(w => w.Offset).ThenBy(w => w.Name, StringComparer.Ordinal).ToArray();
        foreach (var weight in sorted)
        {
            if (weight.Name.Length is 0 or > 1024 || weight.Name == "__metadata__" ||
                weight.Dimensions.Length > 16 || weight.Ggml != null || weight.Offset < 0 ||
                weight.Length != TensorSource.ByteLength(weight.DType, weight.Dimensions) ||
                weight.Offset > (storage?.AddressBytes ?? sourceBytes) - weight.Length) throw Invalid();
            if (weight.SourceLayout is { } source)
            {
                if (source.Stride != 0 || source.Split) throw Invalid();
                TensorSource.Validate(weight, sourceBytes);
            }
            var view = PhysicalView(weight);
            if (!_bindings.TryAdd(weight.Name, view) || !_physical.TryAdd(view.Tensor.Name, view.Tensor)) throw Invalid();
        }
        Storage = storage ?? (sorted.Any(w => w.SourceLayout?.Parts is { Length: > 1 })
            ? new GraphStorage(_physical.Values) : null);
        byte[] directory = HubClient.CompactHeader(sorted);
        if (directory.Length > maximum) throw Invalid();
        Header = directory[8..];
        LogicalBytes = checked(directory.LongLength + sorted.Sum(w => w.Length));
        SafeTensorArchive.ParseHeader(_logical, "state", Header, LogicalBytes);
        if (Storage == null) _sharedViews = FindSharedViews(sorted, Header);
    }

    private static Binding PhysicalView(WeightSlice weight)
    {
        if (weight.SourceLayout is not { Kernel: true }) return new(weight, null);
        // Keras and Flax store [spatial..., in, out]. Make the conversion an ONNX
        // operation so the planner budgets its workspace and owns its lifetime.
        var shape = weight.Dimensions;
        int n = shape.Length;
        var raw = weight with
        {
            Name = "infinitegpu.storage." + weight.Name,
            Dimensions = [.. shape.AsSpan(2), shape[1], shape[0]],
            SourceLayout = weight.SourceLayout with { Kernel = false }
        };
        return new(raw, [n - 1, n - 2, .. Enumerable.Range(0, n - 2)]);
    }

    public Binding Resolve(string name) =>
        _bindings.TryGetValue(name, out var item) ? item : throw Invalid();

    private static InvalidDataException Invalid() =>
        new("The checkpoint directory cannot be bound to dense model state.");
}
