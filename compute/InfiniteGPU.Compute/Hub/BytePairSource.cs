using System.Security.Cryptography;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed record BytePairSource(int VocabBytes, int MergesBytes, string Digest)
{
    internal void Validate(int limit, long size)
    {
        if (VocabBytes <= 0 || MergesBytes < 0 || (long)VocabBytes + MergesBytes > limit ||
            size <= 0 || size > limit || Digest is not { Length: 64 } || !Digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid BPE tokenizer source.");
    }
}

public sealed partial record HubRevision
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BytePairSource? BytePairs { get; init; }
}
