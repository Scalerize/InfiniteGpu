using System.Text.Json.Serialization;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal static class ImageFeatureMaps
{
    private sealed record Results<T>([property: JsonPropertyName("feature_maps")] T[] Maps,
        [property: JsonPropertyName("cls_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        float[][]? ClassTokens);

    // All maps in a pyramid have the same rank. Each level keeps its own dimensions.
    internal static PipelineReply Encode(Tensor[] maps, float[][]? classes = null)
    {
        if (maps.Length == 0) throw new InvalidDataException("No image features were selected.");
        if (maps[0].ndim == 2)
            return PipelineReply.Data(new Results<float[][]>(maps.Select(m =>
                Neural.Floats(m).Chunk(checked((int)m.size(1))).ToArray()).ToArray(), classes));
        return PipelineReply.Data(new Results<float[][][]>(maps.Select(m =>
            Neural.Floats(m).Chunk(checked((int)m.size(2))).Chunk(checked((int)m.size(1))).ToArray()).ToArray(), classes));
    }
}
