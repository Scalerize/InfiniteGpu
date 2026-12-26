using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public GatedDecoderGeometry? Gated { get; init; }

    private static int GatedBlock(string name, GatedDecoderGeometry geometry)
    {
        if (name.StartsWith(GatedDecoderGeometry.Language, StringComparison.Ordinal))
        {
            if (Layer(name, GatedDecoderGeometry.Language + "layers.") is { } i)
            {
                if (i >= geometry.TextConfig.NumHiddenLayers) throw new InvalidDataException("Invalid decoder layer.");
                return checked(geometry.Embedding + 1 + i);
            }
            if (name.StartsWith(GatedDecoderGeometry.Language + "embed_tokens.", StringComparison.Ordinal))
                return geometry.Embedding;
            if (name.StartsWith(GatedDecoderGeometry.Language + "norm.", StringComparison.Ordinal))
                return geometry.Projection;
        }
        if (name.StartsWith("lm_head.", StringComparison.Ordinal)) return geometry.Projection;
        if (geometry.VisionConfig is not { } tower) return Unused;
        if (name.StartsWith(GatedDecoderGeometry.Vision, StringComparison.Ordinal))
        {
            if (Layer(name, GatedDecoderGeometry.Vision + "layers.") is { } i)
            {
                if (i >= tower.NumHiddenLayers) throw new InvalidDataException("Invalid visual layer.");
                return checked(i + 1);
            }
            return name.StartsWith(GatedDecoderGeometry.Vision + "ln_post.", StringComparison.Ordinal)
                ? geometry.Embedding - 1 : 0;
        }
        if (name.StartsWith("model.vision_projection.", StringComparison.Ordinal) ||
            name.StartsWith("model.vision_adapter.", StringComparison.Ordinal)) return geometry.Embedding - 1;
        return Unused;
    }

    private PipelineLayout MeasureGated(IReadOnlyCollection<WeightSlice> tensors, long metadataBytes)
    {
        var index = new BlockMatrixIndex(tensors);
        var blocks = new BlockFootprint[Blocks];
        var matrices = new HashSet<MatrixOperand>();
        var projections = new List<ProjectionCost>();
        foreach (var t in tensors)
        {
            int block = BlockFor(t.Name);
            if (block == Unused) continue;
            if (index.For(t.Name) is { } compressed)
            {
                if (BlockFor(compressed.Values.Name) != block)
                    throw new InvalidDataException("A quantization scale cannot be placed separately.");
                // Compressed projections stay on disk. Their shared tile is reserved once per active
                // operator in Workspace. Charging all packed bytes here would count unused resident copies.
                blocks[block] += new BlockFootprint(0, t.Length);
                continue;
            }
            int width = t.DType switch
            {
                "F32" => 4, "BF16" or "F16" => 2,
                _ => throw new NotSupportedException(TensorProgram.Incomplete)
            };
            long elements = t.Dimensions.Aggregate(1L, (n, d) => checked(n * d));
            if (checked(elements * width) != t.Length) throw new InvalidDataException("Invalid weight shape.");
            blocks[block] += new BlockFootprint(checked(elements * sizeof(float)), t.Length);
            if (t.Dimensions is [var rows, var columns])
            {
                matrices.Add(new(block, columns, rows));
                if (ProjectionTiles.ResidentBytes(t, out bool newer) is > 0 and var bytes)
                    projections.Add(new(block, bytes, columns, newer));
            }
        }
        if (blocks.Any(x => x.Transfer <= 0)) throw new NotSupportedException(TensorProgram.Incomplete);
        var decoder = DecoderConfig.FromGated(Gated!.TextConfig, tensors);
        return new(this, blocks, default, metadataBytes)
        {
            Matrices = matrices.ToArray(), Projections = projections.ToArray(),
            Feedback = new(Gated.Embedding, decoder.Shape, Gated.VisionConfig?.Tokens ?? 0)
        };
    }
}
