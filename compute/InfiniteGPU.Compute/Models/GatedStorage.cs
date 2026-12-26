using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Physical projection format. A scalar and a one-element vector have distinct SafeTensors shapes.</summary>
public enum ProjectionStorage
{
    Float, Half, BFloat, MxFp8, NvFp4Scalar, NvFp4Vector, NvFp4WithInput, NvFp4WithVectorInput,
    NvFp4VectorWithScalarInput, NvFp4ScalarWithVectorInput
}

public readonly record struct GatedLayerStorage(ProjectionStorage Query, ProjectionStorage Key, ProjectionStorage Value,
    ProjectionStorage AttentionGate, ProjectionStorage Output, ProjectionStorage Gate, ProjectionStorage Up, ProjectionStorage Down);

/// <summary>Compact decoder-only storage plan. A peer can reconstruct and verify every assigned physical tensor.</summary>
public sealed record GatedStorage(ProjectionStorage Tokens, ProjectionStorage Head, GatedLayerStorage[] Layers, string NormType)
{
    private sealed record SliceIndex(TransformerShape Model, TensorStorage? Storage,
        int Queries, int Keys, int Channels, bool Calibrated);
    private SliceIndex? _slices;

    public bool Equals(GatedStorage? other) => other != null && Tokens == other.Tokens && Head == other.Head &&
        NormType == other.NormType && Layers.AsSpan().SequenceEqual(other.Layers);

    public override int GetHashCode() => HashCode.Combine(Tokens, Head, NormType, Layers.Length);

    internal TensorStorage? SliceStorage(TransformerShape model)
    {
        var index = Volatile.Read(ref _slices);
        if (index != null && index.Model == model) return index.Storage;
        Validate(model.Layers);
        var shapes = WeightLayout.Enumerate(model, new(0, model.Layers), false);
        var measured = TensorStorage.Mixed(model, shapes);
        int queries = 0, keys = 0, channels = 0;
        bool calibrated = Head >= ProjectionStorage.NvFp4WithInput;
        foreach (var layer in Layers)
        {
            Add(layer.Query, ref queries);
            Add(layer.AttentionGate, ref queries);
            Add(layer.Output, ref queries);
            Add(layer.Key, ref keys);
            Add(layer.Value, ref keys);
            Add(layer.Gate, ref channels);
            Add(layer.Up, ref channels);
            Add(layer.Down, ref channels);
        }
        Volatile.Write(ref _slices, new(model, measured, queries, keys, channels, calibrated));
        return measured;

        void Add(ProjectionStorage type, ref int count)
        {
            if (Dense(type)) count++;
            if (type >= ProjectionStorage.NvFp4WithInput) calibrated = true;
        }
    }

    // Called with the local geometry after the original storage index has been validated.
    // Compressed projections stream in every mode. Calibrated W4A4 makes one FP32 copy on
    // the CPU and may need a second copy on the target device.
    internal long SliceBytes(TransformerShape local, Workload job, TensorSlice slice)
    {
        var index = Volatile.Read(ref _slices) ?? throw new InvalidDataException("Unmeasured gated storage.");
        checked
        {
            long width = local.Width;
            long widest = Math.Max(width, Math.Max(local.QueryWidth, local.Expansion));
            long buffers = 3L * Math.Max(PipelinePlanner.ConversionBufferBytes, widest * sizeof(float));
            if (index.Calibrated) buffers += 2L * job.ChunkTokens * widest * sizeof(float);
            long norms = width * ((slice.Heads == 0 ? 2L : 4L) * local.Layers + (slice.Index == 0 ? 1 : 0));
            long elements = 0;
            if (!job.StreamWeights)
            {
                int rows = slice.TokenCount > 0 ? slice.TokenCount : slice.Index == 0 ? local.Vocabulary : 0;
                elements = width * ((long)index.Queries * local.QueryWidth + (long)index.Keys * local.KeyValueWidth +
                    (long)index.Channels * local.Expansion + (Dense(Head) ? rows : 0));
            }
            return buffers + (norms + elements) * job.WeightBytes;
        }
    }

    // The input vocabulary is a row lookup. Quantized projections stream through
    // the same bounded conversion tile, never through an immutable dense transform.
    internal bool HasDenseProjection => Dense(Head) || Layers.Any(static l =>
        Dense(l.Query) || Dense(l.Key) || Dense(l.Value) || Dense(l.AttentionGate) || Dense(l.Output) ||
        Dense(l.Gate) || Dense(l.Up) || Dense(l.Down));

    private static bool Dense(ProjectionStorage type) => type < ProjectionStorage.MxFp8;

    internal static GatedStorage Read(GatedTextGeometry text, IReadOnlyCollection<WeightSlice> tensors)
    {
        const string prefix = GatedDecoderGeometry.Language;
        var index = new BlockMatrixIndex(tensors);
        var map = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        string norm = map[prefix + "norm.weight"].DType;
        var layers = new GatedLayerStorage[text.NumHiddenLayers];
        for (int i = 0; i < layers.Length; i++)
        {
            string layer = prefix + $"layers.{i}.";
            string attention = layer + "self_attn.", mlp = layer + "mlp.";
            layers[i] = new(Encoding(attention + "q_proj"), Encoding(attention + "k_proj"),
                Encoding(attention + "v_proj"), Encoding(attention + "gate_proj"), Encoding(attention + "o_proj"),
                Encoding(mlp + "gate_proj"), Encoding(mlp + "up_proj"), Encoding(mlp + "down_proj"));
        }
        return new(Encoding(prefix + "embed_tokens"), Encoding("lm_head"), layers, norm);

        ProjectionStorage Encoding(string key) => index.Encoding(map[key + ".weight"]);
    }

    internal void Validate(int depth)
    {
        if (Layers == null || Layers.Length != depth || NormType is not ("F32" or "F16" or "BF16") ||
            !Enum.IsDefined(Tokens) || !Enum.IsDefined(Head))
            throw new InvalidDataException("Invalid decoder storage plan.");
        foreach (var l in Layers)
            if (!Enum.IsDefined(l.Query) || !Enum.IsDefined(l.Key) || !Enum.IsDefined(l.Value) ||
                !Enum.IsDefined(l.AttentionGate) || !Enum.IsDefined(l.Output) || !Enum.IsDefined(l.Gate) ||
                !Enum.IsDefined(l.Up) || !Enum.IsDefined(l.Down))
                throw new InvalidDataException("Unknown projection encoding.");
    }

    // Runtime rows are streamed. Account for the row tile once and retain only ordinary dense matrices and norms.
    internal long Bytes(TransformerShape shape, LayerRange range, int residentWidth = 0)
    {
        checked
        {
            int width = shape.Width, query = shape.QueryWidth, kv = shape.KeyValueWidth;
            int normWidth = residentWidth > 0 ? residentWidth : NormType == "F32" ? 4 : 2;
            long widest = Math.Max(Math.Max(shape.Width, shape.QueryWidth), shape.Expansion);
            long bytes = residentWidth > 0 ? 3L * Math.Max(PipelinePlanner.ConversionBufferBytes, widest * sizeof(float)) : 0;
            if (range.Start == 0 && residentWidth == 0) bytes += Matrix(Tokens, shape.EmbeddingElements);
            for (int i = range.Start; i < range.End; i++)
            {
                var layout = Layers[i];
                long q = (long)query * width, k = (long)kv * width, ff = (long)shape.Expansion * width;
                bytes += 4L * width * normWidth + Matrix(layout.Query, q) + Matrix(layout.Key, k) +
                    Matrix(layout.Value, k) + Matrix(layout.AttentionGate, q) + Matrix(layout.Output, q) +
                    Matrix(layout.Gate, ff) + Matrix(layout.Up, ff) + Matrix(layout.Down, ff);
            }
            if (range.End == shape.Layers) bytes += (long)width * normWidth + Matrix(Head, shape.EmbeddingElements);
            return bytes;
        }

        long Matrix(ProjectionStorage encoding, long elements)
        {
            checked
            {
                if (residentWidth > 0)
                    return Dense(encoding) ? elements * residentWidth : 0;
                return encoding switch
                {
                    ProjectionStorage.Float => 4L * elements,
                    ProjectionStorage.Half or ProjectionStorage.BFloat => 2L * elements,
                    ProjectionStorage.MxFp8 => elements + elements / 32,
                    >= ProjectionStorage.NvFp4WithInput =>
                        elements / 2 + elements / 16 + 8,
                    _ => elements / 2 + elements / 16 + 4
                };
            }
        }
    }
}
