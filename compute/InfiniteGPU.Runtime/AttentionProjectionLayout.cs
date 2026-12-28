using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public readonly record struct AttentionProjectionLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public AttentionProjectionLayout(PackedAttentionProjection op, TensorSpec packed, TensorSpec bias, bool shared = false)
    {
        if (packed.Type != ScalarType.Float32 || bias.Type != packed.Type ||
            packed.Dimensions is not [var batch, var length, var width] ||
            bias.Dimensions is not [var channels] || width != channels || width % (3L * op.Heads) != 0)
            throw new InvalidDataException("Expected QKV [batch, tokens, 3 * heads * width] with matching bias.");
        Output = new(packed.Type, [batch, op.Heads, length, width / 3 / op.Heads]);
        // A shared bias addition and reshape precede one Gather and Transpose per projected port.
        // Query scaling needs its own intermediate and a scalar coefficient.
        Workspace = (shared ? 0 : 2L * packed.Bytes + 5 * sizeof(long)) + Output.Bytes + sizeof(long) +
            (op.Projection == 0 ? (long)Output.Bytes + sizeof(float) : 0L);
        Work = (shared ? 0L : packed.Bytes / sizeof(float)) +
            (op.Projection == 0 ? 3L : 2L) * Output.Bytes / sizeof(float);
    }
}
