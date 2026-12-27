using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Interaction between simultaneous latent fields, or successive groups
/// of latent frames. All dimensions refer to latent frames before VAE expansion.</summary>
public sealed record VideoStreams(string? Auxiliary = null, int BlockFrames = 0, int HistoryFrames = 0)
{
    [JsonIgnore] public bool Paired => Auxiliary != null;
    [JsonIgnore] public bool Causal => BlockFrames > 0;
    internal static VideoStreams? Read(JsonElement source)
    {
        if (!source.TryGetProperty("video_streams", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        var settings = value.Deserialize<VideoStreams>(ComponentCheckpoint.Encoding);
        if (settings == null || !JsonElement.DeepEquals(value,
            JsonSerializer.SerializeToElement(settings, ComponentCheckpoint.Encoding)) ||
            !(settings is { Auxiliary: "depth", BlockFrames: 0, HistoryFrames: 0 } ||
              settings is { Auxiliary: null, BlockFrames: >= 1 and <= 16 } &&
              settings.HistoryFrames == settings.BlockFrames))
            throw new NotSupportedException("Unsupported latent stream geometry.");
        return settings;
    }
}
