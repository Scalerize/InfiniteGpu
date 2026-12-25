using System.Text.Json;
using System.Text.Json.Nodes;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Layout shared by the standalone and cooperative sequence decoders.</summary>
public sealed record SequencePositions(string Prefix, int PositionOffset, bool NormalizeBefore, bool Sinusoidal = false)
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal JsonNode Write() => JsonSerializer.SerializeToNode(this, Options)!;
}
