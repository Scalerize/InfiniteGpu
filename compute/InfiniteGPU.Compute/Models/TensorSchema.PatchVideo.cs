using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram LearnedVideo(string root, long[] kernel)
    {
        bool tubelets = kernel.Length == 5;
        int width = (int)kernel[0];
        int depth = tubelets ? (int)kernel[2] : 1;
        int height = (int)kernel[^2], patch = (int)kernel[^1];
        int image = Number("image_size"), frames = Number("num_frames");
        // Early ViViT exports describe the entire clip as [frames, height, width].
        // Preserve the canonical fields in the resolved config on every provider.
        if (tubelets && _config.TryGetProperty("video_size", out var video) && video.ValueKind == JsonValueKind.Array)
        {
            if (video.GetArrayLength() != 3 || video[0].ValueKind != JsonValueKind.Number ||
                !video[0].TryGetInt32(out frames) || video[1].ValueKind != JsonValueKind.Number ||
                !video[1].TryGetInt32(out image) || !Matches(video[2], image))
                throw new NotSupportedException(TensorProgram.Incomplete);
            Dimension("num_frames", frames);
            Dimension("image_size", image);
        }
        if (kernel[1] != 3 || image < height || image < patch || frames < depth)
            throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("num_channels", 3);
        Dimension("hidden_size", width);
        Attention("num_attention_heads", width);
        string stem = root + "embeddings.";
        string layers = root + "encoder.layer.";
        bool temporal = Has(layers + "0.temporal_attention.attention.qkv.weight");
        var mode = tubelets ? PatchVideoAttention.Tubelets : temporal ? PatchVideoAttention.Divided :
            Has(stem + "time_embeddings") ? PatchVideoAttention.Joint : PatchVideoAttention.Spatial;
        if (tubelets)
        {
            if (temporal || Has(stem + "time_embeddings")) throw new NotSupportedException(TensorProgram.Unknown);
            if (_config.TryGetProperty("tubelet_size", out var size))
            {
                if (size.ValueKind == JsonValueKind.Array)
                {
                    if (size.GetArrayLength() != 3 || !Matches(size[0], depth) ||
                        !Matches(size[1], height) || !Matches(size[2], patch))
                        throw new NotSupportedException(TensorProgram.Incomplete);
                }
                else Dimension("tubelet_size", depth);
            }
        }
        else
        {
            if (height != patch) throw new NotSupportedException(TensorProgram.Unknown);
            Dimension("patch_size", patch);
            string expected = mode switch
            {
                PatchVideoAttention.Divided => "divided_space_time",
                PatchVideoAttention.Spatial => "space_only",
                _ => "joint_space_time"
            };
            if (_config.TryGetProperty("attention_type", out var attention) &&
                (attention.ValueKind != JsonValueKind.String || attention.GetString() != expected))
                throw new NotSupportedException(TensorProgram.Unknown);
            if (mode != PatchVideoAttention.Spatial) Table("time_embeddings", frames);
        }

        ImageBias(stem + "patch_embeddings.projection", width);
        Table("cls_token", 1);
        bool packed = Has(layers + "0.attention.attention.qkv.weight");
        int count = Count(layers, packed ? ".attention.attention.qkv.weight" : ".attention.attention.query.weight");
        int expansion = (int)Shape(layers + "0.intermediate.dense.weight", 2)[0];
        Dimension("num_hidden_layers", count);
        Dimension("intermediate_size", expansion);
        for (int i = 0; i < count; ++i)
        {
            string layer = $"{layers}{i}.";
            BindPatchLayer(layer, width, expansion, packed);
            if (Has(layer + "temporal_attention.attention.qkv.weight") != temporal)
                throw new NotSupportedException(TensorProgram.Incomplete);
            if (!temporal) continue;
            ImageNorm(layer + "temporal_layernorm", width);
            ImageLinear(layer + "temporal_attention.attention.qkv", checked(3 * width), width);
            ImageLinear(layer + "temporal_attention.output.dense", width, width);
            ImageLinear(layer + "temporal_dense", width, width);
        }
        ImageNorm(root + "layernorm", width);
        int classes = Has("classifier.weight") ? (int)Shape("classifier.weight", 2)[0] : 0;
        if (classes > 0)
        {
            Dimension("num_labels", classes);
            ImageLinear("classifier", classes, width);
        }
        else if (Has("classifier.bias")) throw new NotSupportedException(TensorProgram.Incomplete);
        var geometry = new PatchVideoGeometry(root, mode, image, frames, depth, height, patch, width,
            expansion, Number("num_attention_heads"), count, classes);
        geometry.Validate();
        Table("position_embeddings", tubelets ? geometry.Tokens : geometry.Patches + 1);
        Resolved["patch_video"] = JsonSerializer.SerializeToNode(geometry, PatchVideoGeometry.Options);
        string implementation = tubelets ? "vivit" : "timesformer";
        return classes == 0 ? Model(implementation, "video-feature-extraction") :
            Model(implementation, "video-classification", "video-feature-extraction");

        void Table(string name, int rows)
        {
            if (!Shape(stem + name, 3).AsSpan().SequenceEqual([1L, rows, width]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }

        static bool Matches(JsonElement element, int value) =>
            element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int n) && n == value;
    }
}
