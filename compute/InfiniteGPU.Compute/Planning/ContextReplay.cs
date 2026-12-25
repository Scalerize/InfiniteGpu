namespace InfiniteGPU.Compute.Planning;

/// <summary>A switch of rotary factors incurs one fresh prefill for this sequence. Its
/// first token replaces the normal continuation input. Count the extra release in Calls.</summary>
public readonly record struct ContextReplay(int Positions, int Calls)
{
    public static int Boundary(TransformerShape shape, Workload job) =>
        shape.Scaling is { Adaptive: true } bands && bands.OriginalContext < job.ContextTokens
            ? bands.OriginalContext : int.MaxValue;

    public static ContextReplay For(TransformerShape shape, Workload job, long prompt, long generated)
    {
        int boundary = Boundary(shape, job);
        return boundary < int.MaxValue && prompt <= boundary && generated - 1 > boundary - prompt
            ? new(boundary, 1 + boundary / job.ChunkTokens) : default;
    }
}
