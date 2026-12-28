using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Cost hint for one resolved inference graph. Never a placement permission, resource limit or price.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphWorkloadDto(long Operations, long TensorBytes, int Steps, Fp32Workload Arithmetic)
{
    // Estimates can round-trip through the desktop web view. Discard values outside
    // the exact JSON integer range, even if a native caller could represent them.
    internal const long SafeInteger = 9_007_199_254_740_991L;
    public long WeightBytes { get; init; }
    public long FeedBytes { get; init; }
    // A feed may also be a result. It crosses the network twice but shares one tensor.
    public long OutputBytes { get; init; }

    [JsonIgnore]
    public bool Valid => Operations is > 0 and <= SafeInteger && TensorBytes is > 0 and <= SafeInteger &&
        Steps is > 0 and <= 65_536 && Arithmetic != default && Arithmetic.Fits(Operations) &&
        WeightBytes >= 0 && FeedBytes >= 0 && WeightBytes <= TensorBytes && FeedBytes <= TensorBytes - WeightBytes &&
        OutputBytes >= 0 && OutputBytes <= TensorBytes;
}
