namespace InfiniteGPU.Runtime;

/// <summary>Read-only, contiguous tensor buffers in the input order of a single region invocation.</summary>
public interface IRegionInputs
{
    int Count { get; }
    ReadOnlySpan<byte> this[int slot] { get; }
}
