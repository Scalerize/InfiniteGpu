using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>One type code per logical tensor in WeightLayout order. The lease never needs to
/// carry names, vocabulary data, tensor offsets or a copy of the complete GGUF directory.</summary>
public sealed record DecoderStorage(byte[] Encodings, bool AdjacentRotary, bool IsGguf = true)
{
    private sealed record Index(TransformerShape Shape, Dictionary<string, TensorShape> Tensors,
        long[] Prefix, long[] Vectors, long[] Dense, long[] Active, ProjectionGroup[] Attention, ProjectionGroup[] FeedForward,
        long Embedding, long Positions, long Head, long Norm, long LogitBias, ChannelWorkspace[] WideChannels,
        int[]? InputColumns)
    {
        internal readonly Lazy<TensorStorage?> Slices = new(() => TensorStorage.Mixed(Shape, Tensors.Values));
        internal readonly int WidestInput = InputColumns?.Max() ?? 0;
        internal readonly long LargestLoad = WideChannels.Length == 0 ? 0 : WideChannels.Max(c => c.Loading);
        internal readonly long LargestStream = WideChannels.Length == 0 ? 0 : WideChannels.Max(c => c.Streaming);
    }
    private Index? _index;
    public PackingTable? Packing { get; init; }

    public bool Equals(DecoderStorage? other) => other != null && Packing == other.Packing && IsGguf == other.IsGguf && AdjacentRotary == other.AdjacentRotary &&
        (ReferenceEquals(Encodings, other.Encodings) || Encodings.AsSpan().SequenceEqual(other.Encodings));
    public override int GetHashCode() => HashCode.Combine(IsGguf, AdjacentRotary, Encodings.Length, Packing);

    internal IEnumerable<TensorShape> Physical(TransformerShape shape, IEnumerable<TensorShape> logical)
    {
        var index = Get(shape);
        foreach (var t in logical)
        {
            var item = index.Tensors[t.Name];
            yield return item;
            if (item.Packing is not { } packing) continue;
            foreach (var parameter in packing.Parameters(item)) yield return parameter;
        }
    }

    internal void Validate(TransformerShape model) => _ = Get(model);
    internal TensorStorage SliceStorage(TransformerShape model) => Get(model).Slices.Value ??
        throw new InvalidDataException("The selected quantization groups cannot be divided.");
    internal TensorAlignment? SliceAlignment(TransformerShape model) => Get(model).Slices.Value?.Alignment;

    // Reserve the largest calibrated input and any excess over the ordinary
    // conversion tiles. Both are reused across projections and layers.
    internal long SliceWorkspace(TransformerShape model, bool stream, int tokens)
    {
        var index = Get(model);
        return checked(2L * tokens * index.WidestInput * sizeof(float) + Math.Max(0,
            stream ? index.LargestStream - 3L * PipelinePlanner.ConversionBufferBytes :
                index.LargestLoad - 2L * PipelinePlanner.ConversionBufferBytes));
    }

    internal GroupedPacking? PackingFor(TransformerShape model, string name)
    {
        if (Packing == null) return null;
        var tensors = Get(model).Tensors;
        if (tensors.TryGetValue(name, out var item)) return item.Packing;
        int dot = name.LastIndexOf('.');
        return dot < 0 ? null : tensors.GetValueOrDefault(name[..(dot + 1)] + "weight")?.Packing;
    }

    // At most one quantized input is alive per projection. Allow for the
    // contiguous FP32 copy plus its conversion on the target device.
    internal long ActivationBytes(TransformerShape model, LayerRange layers, bool projection, int tokens)
    {
        var columns = Get(model).InputColumns;
        if (columns == null) return 0;
        int width = projection ? columns[^1] : 0;
        for (int i = layers.Start; i < layers.End; ++i) width = Math.Max(width, columns[i]);
        return checked(2L * tokens * width * sizeof(float));
    }

    internal long LayerElements(TransformerShape model, LayerRange layers)
    {
        var prefix = Get(model).Active;
        return prefix[layers.End] - prefix[layers.Start];
    }

    internal ProjectionGroup Projections(TransformerShape model, int layer, char part)
    {
        var index = Get(model);
        if (layer < 0) return new(model.EmbeddingElements, model.Tied ? index.Embedding : index.Head);
        return part switch
        {
            ProjectionRetention.Attention => index.Attention[layer],
            ProjectionRetention.FeedForward => index.FeedForward[layer],
            _ => index.Attention[layer] + index.FeedForward[layer]
        };
    }

    internal long ResidentBytes(TransformerShape model, LayerRange layers, bool projection, int width, bool stream)
    {
        var index = Get(model);
        var prefix = stream ? index.Vectors : index.Dense;
        checked
        {
            long rows = prefix[layers.End] - prefix[layers.Start] +
                (model.CrossAttention?.Relative?.SharedElements(model.Heads) ?? 0L) +
                (layers.End == model.Layers ? model.FinalElements : 0) +
                (layers.Start == 0 ? model.ResidentPositions(stream) : 0) +
                (projection && index.LogitBias > 0 ? model.Vocabulary : 0) +
                (!stream && projection ? model.EmbeddingElements : 0);
            long widest = Math.Max(model.StateWidth, Math.Max(model.ProjectedQueryWidth, model.Expansion));
            if (model.Experts is { } experts)
                widest = Math.Max(widest, Math.Max(experts.Channels, experts.SharedChannels));
            if (model.Absolute != null) widest = Math.Max(widest, 3L * model.Width);
            long tile = Math.Max(PipelinePlanner.ConversionBufferBytes, widest * sizeof(float));
            // A dense conversion already has a single input buffer in the stage peak.
            // Quantized rows may additionally require unpacking and device transfer.
            long conversion = (stream ? 3 : IsGguf || Packing != null ? 2 : 0) * tile;
            foreach (var packed in index.WideChannels)
                if (packed.Layer < 0 ? projection : packed.Layer >= layers.Start && packed.Layer < layers.End)
                    conversion = Math.Max(conversion, stream ? packed.Streaming : packed.Loading);
            long rates = model.StateSpace is { } state
                ? (long)layers.Count * model.Expansion * state.States * (sizeof(float) - width) : 0;
            long indexBytes = layers.Start == 0 && model.Delta?.Streams?.Lexical != null ? index.Positions : 0;
            return rows * width + conversion + rates + indexBytes;
        }
    }

    internal long Bytes(TransformerShape model, LayerRange layers, bool returnToEmbedding)
    {
        var index = Get(model);
        bool head = layers.End == model.Layers;
        checked
        {
            long projection = !head || returnToEmbedding || layers.Start == 0 && model.Tied ? 0 :
                model.Tied ? index.Embedding : index.Head;
            return index.Prefix[layers.End] - index.Prefix[layers.Start] + projection + model.SharedWeightBytes +
                ((returnToEmbedding ? layers.Start == 0 : head) ? index.LogitBias : 0) +
                (layers.Start == 0 ? index.Embedding + index.Positions : 0) + (head ? index.Norm : 0);
        }
    }

    private Index Get(TransformerShape shape)
    {
        var cached = Volatile.Read(ref _index);
        if (cached != null && cached.Shape == shape) return cached;
        if (Encodings == null || shape.Layers <= 0 || Encodings.Length < shape.Layers ||
            IsGguf && shape.Absolute != null || shape.Gated != null || shape.Hybrid != null ||
            Packing != null && (IsGguf || !Packing.Fits(Encodings.Length)) ||
            !IsGguf && AdjacentRotary) throw new InvalidDataException(TensorProgram.Incomplete);
        var tensors = new Dictionary<string, TensorShape>(Encodings.Length, StringComparer.Ordinal);
        long embedding = 0, head = 0, norm = 0, positions = 0, logitBias = 0;
        List<ChannelWorkspace>? wide = null;
        int[]? inputColumns = null;
        var block = shape.LayerPrefix;
        var sharedTable = shape.CrossAttention?.SharedTable;
        string tokens = WeightLayout.Tokens(shape);
        var prefix = new long[shape.Layers + 1];
        var vectors = new long[shape.Layers + 1];
        var dense = new long[shape.Layers + 1];
        var attention = new ProjectionGroup[shape.Layers];
        var feedForward = new ProjectionGroup[shape.Layers];
        int i = 0;
        foreach (var t in WeightLayout.Enumerate(shape, new(0, shape.Layers), false))
        {
            if (i >= Encodings.Length) throw new InvalidDataException(TensorProgram.Incomplete);
            var type = (GgmlType)Encodings[i++];
            if ((type == GgmlType.I64) != (t.StorageType == "I64") ||
                !IsGguf && type is not (GgmlType.F32 or GgmlType.F16 or GgmlType.Bf16 or GgmlType.I64))
                throw new InvalidDataException(TensorProgram.Incomplete);
            var item = Encode(t, type);
            long bytes = item.StorageBytes(4);
            if (Packing?.At(i - 1, item.StorageType) is { } packing)
            {
                if (item.Encoding == null || t.Name == shape.Absolute?.Positions)
                    throw new InvalidDataException(TensorProgram.Incomplete);
                if (packing.Channels && (t.Name == tokens || shape.Absolute != null ||
                    shape.Delta?.Streams?.Lexical != null && PerLayerEmbedding.IsTable(t.Name)))
                    throw new NotSupportedException(TensorProgram.Incomplete);
                item = packing.Physical(t);
                bytes = checked(item.StorageBytes(4) + packing.Parameters(item).Sum(s => s.StorageBytes(4)));
            }
            tensors.Add(t.Name, item);
            if (t.Name == sharedTable)
            {
                if (bytes != shape.SharedWeightBytes) throw new InvalidDataException(TensorProgram.Incomplete);
                continue;
            }
            if (RotaryWeights.Includes(t.Name))
            {
                if (!IsGguf || type != GgmlType.F32) throw new InvalidDataException(TensorProgram.Incomplete);
                continue;
            }
            if (t.Name == tokens)
            {
                embedding = bytes;
                if (shape.Tied && item.Packing is { Scaled: true }) IncludeChannels(-1, t, item);
            }
            else if (t.StorageType == "I64") positions = checked(positions + bytes);
            else if (t.Name == "final_logits_bias") logitBias = bytes;
            else if (t.Name == shape.HeadName)
            {
                head = bytes;
                IncludeChannels(-1, t, item);
            }
            else if (t.Name == shape.Absolute?.Positions || shape.CrossAttention?.IsInput(t.Name) == true)
                positions = checked(positions + bytes);
            else if (shape.Latent?.Loop is { } loop && t.Name.StartsWith(loop.GatePrefix, StringComparison.Ordinal))
            {
                int slot = loop.Start + 1;
                prefix[slot] = checked(prefix[slot] + bytes);
                dense[slot] = checked(dense[slot] + t.Elements);
                vectors[slot] = checked(vectors[slot] + t.Elements);
            }
            else if (!t.Name.StartsWith(block, StringComparison.Ordinal)) norm = checked(norm + bytes);
            else
            {
                var key = t.Name.AsSpan(block.Length);
                int index = int.Parse(key[..key.IndexOf('.')], System.Globalization.CultureInfo.InvariantCulture);
                IncludeChannels(index, t, item);
                prefix[index + 1] = checked(prefix[index + 1] + bytes);
                // Lookup tables stay on disk. A request addresses only its n-gram rows.
                if (shape.Delta?.Streams?.Lexical != null && PerLayerEmbedding.IsTable(t.Name)) continue;
                dense[index + 1] = checked(dense[index + 1] + t.Elements);
                if (item.Encoding == null && item.Packing == null || shape.IsStaticTable(t.Name))
                    vectors[index + 1] = checked(vectors[index + 1] + item.Elements);
                else if (shape.Experts == null || !key.Contains(".experts.", StringComparison.Ordinal))
                {
                    var group = ProjectionRetention.Component(key) == ProjectionRetention.FeedForward ? feedForward : attention;
                    group[index] += new ProjectionGroup(t.Elements, bytes);
                }
            }
        }
        if (i != Encodings.Length) throw new InvalidDataException(TensorProgram.Incomplete);
        var active = shape.Experts == null && shape.Latent?.Loop == null ? dense : new long[dense.Length];
        for (int j = 1; j < prefix.Length; ++j)
        {
            if (active != dense)
            {
                var route = shape.Experts;
                long work = dense[j] - (route?.Routed(j - 1) == true ? route.SkippedElements(shape.Width) : 0);
                int passes = shape.Latent?.Loop is { } loop && j > loop.Start && j <= loop.End ? loop.Cycles : 1;
                active[j] = checked(active[j - 1] + work * passes);
            }
            prefix[j] = checked(prefix[j] + prefix[j - 1]);
            vectors[j] = checked(vectors[j] + vectors[j - 1]);
            dense[j] = checked(dense[j] + dense[j - 1]);
        }
        var result = new Index(shape, tensors, prefix, vectors, dense, active, attention, feedForward,
            embedding, positions, head, norm, logitBias, wide?.ToArray() ?? [], inputColumns);
        Volatile.Write(ref _index, result);
        return result;

        void IncludeChannels(int layer, TensorShape logical, TensorShape stored)
        {
            if (stored.Packing is { Scaled: true } bytes)
            {
                if (bytes.Scales?.Input != null)
                {
                    if (shape.Absolute != null) throw new NotSupportedException("Unsupported transposed input calibration.");
                    inputColumns ??= new int[shape.Layers + 1];
                    ref int widestInput = ref inputColumns[layer < 0 ? shape.Layers : layer];
                    widestInput = Math.Max(widestInput, checked((int)logical.Dimensions[^1]));
                }
                var tile = ChannelWorkspace.ByteRows(layer, bytes, logical);
                if (tile.NeedsAdditionalSpace) (wide ??= []).Add(tile);
                return;
            }
            if (stored.Packing is not { Channels: true } format) return;
            var scratch = ChannelWorkspace.Measure(layer, format, logical);
            if (scratch.NeedsAdditionalSpace) (wide ??= []).Add(scratch);
        }
    }

    private static TensorShape Encode(TensorShape t, GgmlType type)
    {
        bool linear = t.Dimensions.Length == 2 && !t.Name.EndsWith(".conv1d.weight", StringComparison.Ordinal) ||
            t.Dimensions.Length == 3 && t.Name.Contains(".experts.", StringComparison.Ordinal);
        string? dense = type switch
        {
            GgmlType.I64 => "I64", GgmlType.F32 => "F32", GgmlType.F16 => "F16", GgmlType.Bf16 => "BF16", _ => null
        };
        if (dense != null) return t with { StorageType = dense, Encoding = linear ? type : null };
        if (!linear || !GgmlBlock.IsQuantized(type)) throw new InvalidDataException(TensorProgram.Incomplete);
        var physical = t.Dimensions.ToArray();
        physical[^1] = GgmlBlock.For(type).RowBytes(physical[^1]);
        return new(t.Name, physical) { Encoding = type, StorageType = "U8" };
    }
}
