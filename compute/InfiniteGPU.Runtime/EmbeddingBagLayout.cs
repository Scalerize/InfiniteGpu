using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class EmbeddingBagLayout
{
    public TensorSpec Output { get; }
    public int Vocabulary { get; }
    public int Width { get; }
    public int Tokens { get; }
    public int Bags { get; }
    public long Workspace { get; }
    public long Work { get; }

    public EmbeddingBagLayout(EmbeddingBag op, TensorSpec weights, TensorSpec indices, TensorSpec offsets)
    {
        if (weights.Type != ScalarType.Float32 || weights.Dimensions.Length != 2 ||
            indices.Type != ScalarType.Int64 || indices.Dimensions.Length != 1 ||
            offsets.Type != ScalarType.Int64 || offsets.Dimensions.Length != 1)
            throw new InvalidDataException("Invalid embedding table, indices or offsets.");
        Vocabulary = (int)weights.Dimensions[0];
        Width = (int)weights.Dimensions[1];
        Tokens = (int)indices.Dimensions[0];
        Bags = (int)offsets.Dimensions[0] - (op.IncludeLastOffset ? 1 : 0);
        if (Bags <= 0) throw new InvalidDataException("Missing embedding bag offsets.");
        long gathered = (long)Tokens * Width;
        long pooled = (long)Bags * Width;
        if (Math.Max(gathered, pooled) > int.MaxValue / sizeof(float) || Tokens >= int.MaxValue / sizeof(long))
            throw new NotSupportedException("Embedding bag workspace is too large.");
        Output = op.Projection switch
        {
            0 => new(ScalarType.Float32, [Bags, Width]),
            1 => new(ScalarType.Int64, [Tokens]),
            _ => new(ScalarType.Int64, [Bags])
        };
        // Prefix counts and gathers are linear in the token count. In particular,
        // there is no batch-by-token membership matrix in this lowering.
        Workspace = (gathered + 3 * pooled + 2L * Bags) * sizeof(float) +
            (9L * Tokens + 10L * Bags + 40) * sizeof(long);
        Work = 2 * gathered + 3 * pooled + 10L * Tokens + 12L * Bags;
    }

    internal void ValidateOffsets(ReadOnlySpan<byte> buffer, bool includeLastOffset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int count = Bags + (includeLastOffset ? 1 : 0);
        if (buffer.Length != count * sizeof(long))
            throw new InvalidDataException("Incorrect embedding bag offsets buffer.");
        var offsets = MemoryMarshal.Cast<byte, long>(buffer);
        if (offsets[0] != 0 || includeLastOffset && offsets[^1] != Tokens)
            throw new InvalidDataException("Embedding bag offsets must span the token vector.");
        for (int i = 1; i < offsets.Length; ++i)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (offsets[i] < offsets[i - 1] || offsets[i] > Tokens)
                throw new InvalidDataException("Embedding bag offsets are not ordered within the token vector.");
        }
    }
}
