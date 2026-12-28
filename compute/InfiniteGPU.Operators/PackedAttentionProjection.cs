namespace InfiniteGPU.Compute.Operators;

/// <summary>Split the packed QKV after applying its bias, scale Q by the
/// reciprocal square root of the head width, and return [batch, head, token, channel].</summary>
public sealed record PackedAttentionProjection : PortableOperation
{
    public int Heads { get; }
    public int Projection { get; }

    public PackedAttentionProjection(long heads, int projection) : base(OperationKind.AttentionProjection)
    {
        if (heads is <= 0 or > int.MaxValue || (uint)projection > 2)
            throw new InvalidDataException("Invalid QKV head count or projection.");
        Heads = (int)heads;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
