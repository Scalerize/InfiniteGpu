using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class EmbeddingBagGradientLayout
{
    public TensorSpec Output { get; }
    public int Vocabulary { get; }
    public int Width { get; }
    public int Tokens { get; }
    public int Bags { get; }
    private int OffsetCount { get; }
    private bool RequiresCounts { get; }
    public long Workspace { get; }
    public long Work { get; }

    public EmbeddingBagGradientLayout(EmbeddingBagAdjoint op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs[0].Type != ScalarType.Float32 ||
            inputs[0].Dimensions.Length != 2 || inputs[op.IndexPort].Dimensions.Length != 1 ||
            inputs[op.IndexPort].Type != ScalarType.Int64 || !inputs[op.OwnerPort].Matches(inputs[op.IndexPort]))
            throw new InvalidDataException("Invalid embedding bag adjoint geometry.");
        Bags = (int)inputs[0].Dimensions[0];
        Width = (int)inputs[0].Dimensions[1];
        Tokens = (int)inputs[op.IndexPort].Dimensions[0];
        if (op.HasOffsets)
        {
            var offsets = inputs[op.IndexPort + 1];
            if (offsets.Type != ScalarType.Int64 || offsets.Dimensions.Length != 1 ||
                offsets.Dimensions[0] != Bags && offsets.Dimensions[0] != Bags + 1L)
                throw new InvalidDataException("Invalid embedding bag offsets.");
            OffsetCount = (int)offsets.Dimensions[0];
        }
        RequiresCounts = !op.PerSample;
        long elements = (long)Tokens * Width;
        if (elements > int.MaxValue / sizeof(float)) throw new NotSupportedException("Embedding gradient exceeds workspace.");
        if (op.Rows is int rows)
        {
            var counts = inputs[op.CountPort];
            if (counts.Type != ScalarType.Int64 || counts.Dimensions.Length != 1 ||
                counts.Dimensions[0] != Bags || !counts.Matches(inputs[op.CountPort + 1]))
                throw new InvalidDataException("Invalid embedding bag counts.");
            Vocabulary = rows;
            Output = new(ScalarType.Float32, [rows, Width]);
            Workspace = Output.Bytes + 2 * elements * sizeof(float) + (4L * Tokens + 8) * sizeof(long);
            Work = 3 * elements + (long)rows * Width + 8L * Tokens + 2L * Bags;
        }
        else
        {
            if (inputs[1].Type != ScalarType.Float32 || inputs[1].Dimensions.Length != 2 ||
                inputs[1].Dimensions[1] != Width)
                throw new InvalidDataException("Invalid embedding table for sample weights.");
            Vocabulary = (int)inputs[1].Dimensions[0];
            Output = new(ScalarType.Float32, [Tokens]);
            Workspace = 3 * elements * sizeof(float) + sizeof(long);
            Work = 4 * elements + 2L * Tokens + Bags;
        }
    }

    // Validate the supplied partition in a single monotonic pass. Empty bags use
    // zero counts. Neither their gradients nor those zeros are selected for division.
    internal void ValidateGrouping(ReadOnlySpan<byte> positions, ReadOnlySpan<byte> boundaries,
        ReadOnlySpan<byte> counts, ReadOnlySpan<byte> auxiliary, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (positions.Length != Tokens * sizeof(long) || boundaries.Length != OffsetCount * sizeof(long) ||
            counts.Length != (RequiresCounts ? Bags * sizeof(long) : 0) || auxiliary.Length != counts.Length)
            throw new InvalidDataException("Incorrect embedding bag partition buffers.");
        var offsets = MemoryMarshal.Cast<byte, long>(boundaries);
        var groups = MemoryMarshal.Cast<byte, long>(positions);
        var sizes = MemoryMarshal.Cast<byte, long>(counts);
        var flags = MemoryMarshal.Cast<byte, long>(auxiliary);
        int cursor = 0;
        for (int group = 0; group < Bags; ++group)
        {
            if ((group & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (OffsetCount != 0 && offsets[group] != cursor)
                throw new InvalidDataException("Embedding bag offsets disagree with token owners.");
            int begin = cursor;
            while (cursor < Tokens && groups[cursor] == group)
            {
                if ((cursor & 1023) == 0) ct.ThrowIfCancellationRequested();
                ++cursor;
            }
            if (RequiresCounts && (sizes[group] != cursor - begin || flags[group] != sizes[group]))
                throw new InvalidDataException("Embedding bag counts do not match the token mapping.");
        }
        if (cursor != Tokens || OffsetCount > Bags && offsets[^1] != Tokens)
            throw new InvalidDataException("Invalid embedding bag ownership.");
    }
}
