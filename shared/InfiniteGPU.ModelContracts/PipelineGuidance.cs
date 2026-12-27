using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Zero keeps the original single-worker guidance implementation.</summary>
[JsonConverter(typeof(JsonNumberEnumConverter<GuidancePreference>))]
public enum GuidancePreference
{
    Serial = 0,
    PreferPair = 1,
    RequirePair = 2
}

/// <summary>One classifier-free guidance interval. Both workers independently
/// reconstruct this geometry from the pinned transformer and scheduler.
/// The leader owns the trajectory, the assistant evaluates only the negative branch.</summary>
public sealed record PipelineGuidance(int Version, int Block, int Steps, int First, int End,
    int Channels, int Frames, int Height, int Width, bool TemporalFirst, bool Image,
    int TextLength, int TextWidth, double Scale)
{
    public const int CurrentVersion = 1;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Required { get; init; }

    [JsonIgnore] public long LatentBytes => checked((long)Channels * Frames * Height * Width * sizeof(float));
    [JsonIgnore] public long PromptBytes => checked((long)TextLength * TextWidth * sizeof(float));
    [JsonIgnore] public long PayloadBytes => checked(PromptBytes + 2L * (End - First) * LatentBytes);

    public void Validate(long maximumTensorBytes)
    {
        if (Version != CurrentVersion || Block <= 0 || Steps <= 0 || First < 0 || First >= End || End > Steps ||
            Channels <= 0 || Frames <= 0 || Height <= 0 || Width <= 0 || TextLength <= 0 || TextWidth <= 0 ||
            !double.IsFinite(Scale) || Scale <= 1 || maximumTensorBytes <= 0)
            throw new InvalidDataException("Invalid parallel guidance interval.");
        long bound = Math.Min(maximumTensorBytes, Array.MaxLength);
        if (PromptBytes > bound || LatentBytes > bound || PayloadBytes <= 0)
            throw new InvalidDataException("Parallel guidance exceeds the tensor transfer limit.");
    }
}

/// <summary>Assignment identity, never included in the repository or cache key.</summary>
public sealed record GuidanceSeat(Guid Scope, bool Negative)
{
    public const string Marker = "{\"guidanceSeat\":{";

    // Only the leader receives the random acknowledgement. A partner proves
    // completion with that value after the final direct response crossed the link.
    public static Guid Session(Guid acknowledgement)
    {
        if (acknowledgement == Guid.Empty) throw new InvalidDataException("A guidance receipt is required.");
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(acknowledgement.ToByteArray(), digest);
        return new Guid(digest[..16]);
    }
}
