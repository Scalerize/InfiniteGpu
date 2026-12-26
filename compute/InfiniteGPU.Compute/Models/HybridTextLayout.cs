using System.Text;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Compile the same logical layout at inspection and lease validation. Prefix sums keep placement O(1).</summary>
internal sealed partial class HybridTextLayout
{
    private readonly record struct Size(long Stored, long Resident, long Streamed, long Compressed, long Elements)
    {
        public static Size operator +(Size a, Size b) => checked(new Size(a.Stored + b.Stored,
            a.Resident + b.Resident, a.Streamed + b.Streamed, a.Compressed + b.Compressed, a.Elements + b.Elements));
        public static Size operator -(Size a, Size b) => new(a.Stored - b.Stored,
            a.Resident - b.Resident, a.Streamed - b.Streamed, a.Compressed - b.Compressed, a.Elements - b.Elements);
    }

    private sealed record Group(TensorShape[] Shapes, Size Size);
    private readonly Group _tokens, _head, _norm;
    private readonly Group? _feedback;
    private readonly Group[] _layers;
    private readonly Size[] _sizes;
    private readonly long _buffer;
    private readonly Dictionary<string, GroupedPacking>? _packing;

    internal GroupedPacking? PackingFor(string name) =>
        _packing != null && _packing.TryGetValue(name, out var value) ? value : null;

    internal static string Inspect(HybridTextGeometry model, IReadOnlyCollection<WeightSlice> tensors)
    {
        var index = new BlockMatrixIndex(tensors);
        var map = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var codes = new StringBuilder();
        _ = new HybridTextLayout(model, shape =>
        {
            if (!map.TryGetValue(shape.Name, out var value)) throw new NotSupportedException(TensorProgram.Incomplete);
            var code = index.Encoding(value);
            codes.Append((char)('A' + (int)code));
            return code;
        }, map);
        return codes.ToString();
    }

    internal static HybridTextLayout Compile(HybridTextGeometry model)
    {
        if (model.Packing != null && !model.Packing.Fits(model.Storage.Length))
            throw new InvalidDataException(TensorProgram.Incomplete);
        int cursor = 0;
        var result = new HybridTextLayout(model, _ =>
        {
            if (cursor >= model.Storage.Length) throw new InvalidDataException(TensorProgram.Incomplete);
            var type = (ProjectionStorage)(model.Storage[cursor++] - 'A');
            return Enum.IsDefined(type) ? type : throw new InvalidDataException(TensorProgram.Incomplete);
        });
        if (cursor != model.Storage.Length) throw new InvalidDataException(TensorProgram.Incomplete);
        return result;
    }

    private HybridTextLayout(HybridTextGeometry model, Func<TensorShape, ProjectionStorage> encoding,
        Dictionary<string, WeightSlice>? source = null)
    {
        int matrixIndex = 0;
        if (model.Packing != null) _packing = new(StringComparer.Ordinal);
        var geometry = model.Geometry;
        long widest = Math.Max(Math.Max(geometry.Width, geometry.Expansion), (long)geometry.Heads * geometry.HeadWidth);
        if (model.Feedback?.Codes.Depth is { } depth)
            widest = Math.Max(widest, Math.Max(Math.Max(depth.Width, depth.Expansion), (long)depth.Heads * depth.HeadWidth));
        _buffer = checked(3L * Math.Max(PipelinePlanner.ConversionBufferBytes, widest * sizeof(float)));
        _tokens = Read([new(model.Tokens, [model.Vocabulary, geometry.Width])]);
        _layers = new Group[geometry.Layers];
        _sizes = new Size[geometry.Layers + 1];
        for (int i = 0; i < _layers.Length; ++i)
        {
            string root = model.Prefix + $"layers.{i}.";
            _layers[i] = Read(WeightLayout.HybridBlock(geometry, root, i));
            _sizes[i + 1] = _sizes[i] + _layers[i].Size;
        }
        _norm = Read([new(model.Prefix + "embedding_norm.weight", [geometry.Width])]);
        _head = model.Tied || model.Feedback != null ? _tokens : Read([new(model.Head, [model.Vocabulary, geometry.Width])]);
        if (model.Feedback != null) _feedback = Read(WeightLayout.HybridCodes(model.Feedback),
            model.Feedback.Prefix + "codebook_embedding.weight");

        Group Read(IEnumerable<TensorShape> logical, string? lookup = null)
        {
            var result = new List<TensorShape>();
            Size size = default;
            foreach (var entry in logical)
            {
                var code = encoding(entry);
                long bytes = 0;
                GroupedPacking? packing = null;
                foreach (var physical in WeightLayout.HybridPhysical(entry, code, model.Packing, matrixIndex++))
                {
                    packing ??= physical.Packing;
                    if (packing != null) _packing!.Add(physical.Name, packing.Value);
                    if (source != null)
                    {
                        if (!source.TryGetValue(physical.Name, out var value)) throw new NotSupportedException(TensorProgram.Incomplete);
                        value.Validate(physical);
                    }
                    result.Add(physical);
                    bytes = checked(bytes + physical.StorageBytes(sizeof(float)));
                }
                bool quantized = code >= ProjectionStorage.MxFp8;
                size += new Size(bytes, quantized || entry.Name == lookup ? 0 : entry.Elements, entry.Dimensions.Length == 2 ? 0 : entry.Elements,
                    quantized || model.Packing != null ? 1 : 0, entry.Elements);
            }
            return new(result.ToArray(), size);
        }
    }

    internal IEnumerable<TensorShape> ForStage(LayerRange layers, bool returnToEmbedding)
    {
        if (layers.Start == 0) foreach (var t in _tokens.Shapes) yield return t;
        if (layers.Start == 0 && _feedback != null) foreach (var t in _feedback.Shapes) yield return t;
        for (int i = layers.Start; i < layers.End; ++i)
            foreach (var t in _layers[i].Shapes) yield return t;
        if (layers.End != _layers.Length) yield break;
        foreach (var t in _norm.Shapes) yield return t;
        if (_feedback == null && !returnToEmbedding && (layers.Start != 0 || !ReferenceEquals(_head, _tokens)))
            foreach (var t in _head.Shapes) yield return t;
    }

    internal long LayerElements(LayerRange range) => _sizes[range.End].Elements - _sizes[range.Start].Elements;
    internal long FeedbackElements => _feedback?.Size.Elements ?? 0;

    internal long Bytes(LayerRange range, bool returnToEmbedding, int width, bool stream)
    {
        bool first = range.Start == 0, last = range.End == _layers.Length;
        var size = _sizes[range.End] - _sizes[range.Start];
        if (last) size += _norm.Size;
        if (_feedback != null)
        {
            if (first) size += _feedback.Size;
            if (first && width == 0) size += _tokens.Size;
        }
        else if (returnToEmbedding ? first : last) size += _head.Size;
        // A lookup-only vocabulary is on disk and consumed by rows. A tied local projection reuses it.
        if (_feedback == null && width == 0 && first && !returnToEmbedding && (!last || !ReferenceEquals(_head, _tokens)))
            size += _tokens.Size;
        if (width == 0) return size.Stored;
        return checked((stream ? size.Streamed : size.Resident) * width + (stream || size.Compressed > 0 ? _buffer : 0));
    }
}
