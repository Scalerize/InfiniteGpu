using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram LocalAttention(string root, bool audio)
    {
        bool combined = audio && Has("text_model.embeddings.word_embeddings.weight");
        var tower = audio && _config.TryGetProperty("audio_config", out _) ? Component("audio_config") : this;
        string stem = root + (audio ? "patch_embed." : "embeddings.");
        string kernel = stem + (audio ? "proj.weight" : "patch_embeddings.projection.weight");
        long[] shape = Shape(kernel, 4);
        if (shape[1] != (audio ? 1 : 3) || shape[2] != shape[3] || audio && Has(stem + "position_embeddings"))
            throw new NotSupportedException(TensorProgram.Unknown);
        int patch = (int)shape[2], sy = patch, sx = patch;
        if (audio && tower._config.TryGetProperty("patch_stride", out var stride))
        {
            if (stride.ValueKind == JsonValueKind.Number) sy = sx = stride.GetInt32();
            else (sy, sx) = (stride[0].GetInt32(), stride[1].GetInt32());
        }
        var image = audio ? default : ImageDimensions("image_size", 224, 224);
        int side = audio ? tower.Number("spec_size", 256) : image.Height;
        if (audio && side < patch || sx < 1 || sx > patch || sy < 1 || sy > patch ||
            audio && (side % sx != 0 || side % sy != 0 || (patch - sx) % 2 != 0 || (patch - sy) % 2 != 0))
            throw new NotSupportedException(TensorProgram.Incomplete);
        if (!audio) tower.Dimension("patch_size", patch);
        tower.Dimension(audio ? "patch_embeds_hidden_size" : "embed_dim", shape[0]);
        string groups = root + (audio ? "layers." : "encoder.layers.");
        var names = new WindowProjectionNames(!audio && Has(groups + "0.blocks.0.attention.q_proj.weight"));
        int levels = Count(groups, ".blocks.0." + names.Query + ".weight");
        int[]? continuous = !audio && Has(groups + "0.blocks.0." + names.Relative + "logit_scale") ? new int[levels] : null;
        int[] depths = new int[levels], widths = new int[levels], heads = new int[levels], expansions = new int[levels];
        int window = 0;
        for (int i = 0; i < levels; ++i)
        {
            string path = groups + i + ".blocks.";
            int count = depths[i] = Count(path, "." + names.Query + ".weight");
            int width = widths[i] = (int)Shape(path + "0." + names.Query + ".weight", 2)[0];
            int expanded = expansions[i] = (int)Shape(path + "0." + names.Expand + ".weight", 2)[0];
            int n = heads[i] = BiasHeads(path + "0." + names.Relative, continuous, i, ref window);
            if (width % n != 0 || i == 0 && width != shape[0]) throw new NotSupportedException(TensorProgram.Incomplete);
            if (i > 0)
            {
                string merge = groups + (i - 1) + ".downsample.";
                int incoming = checked(4 * widths[i - 1]);
                ImageNorm(merge + "norm", continuous == null ? incoming : width);
                ImageLinear(merge + "reduction", width, incoming);
            }
            for (int j = 0; j < count; ++j)
            {
                string block = path + j + ".";
                WindowBias(block + names.Relative, n, window, continuous, i);
                ImageLinear(block + names.Query, width, width);
                ImageLinear(block + names.Key, width, width);
                ImageLinear(block + names.Value, width, width);
                ImageLinear(block + names.Output, width, width);
                ImageNorm(block + "layernorm_before", width);
                ImageNorm(block + "layernorm_after", width);
                ImageLinear(block + names.Expand, expanded, width);
                ImageLinear(block + names.Contract, width, expanded);
            }
        }
        tower.Dimensions("depths", depths);
        tower.Dimensions(audio ? "num_attention_heads" : "num_heads", heads);
        tower.Dimension("window_size", window);
        var picture = audio ? null : ImageWindows(root, side, image.Width, patch, depths, widths, names.Direct, continuous);
        var tasks = new List<string>();
        int textLayers = 0, textWidth = 0, textHeads = 0, textExpansion = 0, positions = 0, projection = 0;
        int mel = 0, audioHidden = 0, textHidden = 0;
        bool fusion = false;
        if (audio)
        {
            Vector(root + "norm.weight", widths[^1]);
            mel = (int)Shape(root + "batch_norm.weight", 1)[0];
            if (side % mel != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            tower.Dimension("num_mel_bins", mel);
            fusion = Has(stem + "mel_conv2d.weight");
            if (fusion)
            {
                Kernel(stem + "mel_conv2d.weight", shape[0], 1, patch, checked(3 * patch));
                FusionBranch(stem + "fusion_model.local_att.", widths[0], 0);
                FusionBranch(stem + "fusion_model.global_att.", widths[0], 1);
            }
            tower.Resolved["enable_fusion"] = fusion;
            if (!ReferenceEquals(tower, this)) Apply("audio_config", tower);
            bool projected = Has("audio_projection.linear1.weight") || Has("audio_projection.linear2.weight");
            if (projected) projection = WindowProjection("audio_projection.", widths[^1], out audioHidden);
            if (combined && projected && Has("text_projection.linear1.weight"))
            {
                var text = Component("text_config");
                if (text.Text() == null) throw new NotSupportedException(TensorProgram.Incomplete);
                text.Resolved["model_type"] = "roberta";
                text.Default("pad_token_id", 1);
                Apply("text_config", text);
                textLayers = Count("text_model.encoder.layer.", ".attention.self.query.weight");
                textWidth = (int)Shape("text_model.embeddings.word_embeddings.weight", 2)[1];
                textHeads = text.Number("num_attention_heads");
                textExpansion = (int)Shape("text_model.encoder.layer.0.intermediate.dense.weight", 2)[0];
                positions = (int)Shape("text_model.embeddings.position_embeddings.weight", 2)[0];
                Matrix("text_model.pooler.dense.weight", textWidth, textWidth);
                if (WindowProjection("text_projection.", textWidth, out textHidden) != projection)
                    throw new NotSupportedException(TensorProgram.Incomplete);
                if (_tensors.TryGetValue("logit_scale_a", out var scale) && scale.Dimensions is [] or [1])
                    tasks.Add("zero-shot-audio-classification");
                tasks.Add("feature-extraction");
            }
        }
        else if (picture?.Classes > 0) tasks.Add("image-classification");

        var grid = new WindowGeometry(root, side, sy, sx, window, depths, widths, heads, expansions, audio,
            textLayers, textWidth, textHeads, textExpansion, positions)
        {
            ProjectionWidth = projection, AudioProjectionHidden = audioHidden, TextProjectionHidden = textHidden,
            MelBands = mel, Fusion = fusion, Image = picture
        };
        Resolved["window_geometry"] = JsonSerializer.SerializeToNode(grid, WindowGeometry.Options);
        tasks.Add(audio ? "audio-feature-extraction" : "image-feature-extraction");
        return Model(audio ? "clap" : "swin", tasks.ToArray());
    }

    private int WindowProjection(string prefix, int input, out int hidden)
    {
        hidden = (int)Shape(prefix + "linear1.weight", 2)[0];
        int output = (int)Shape(prefix + "linear2.weight", 2)[0];
        Matrix(prefix + "linear1.weight", hidden, input);
        Matrix(prefix + "linear2.weight", output, hidden);
        if (Has(prefix + "linear1.bias")) Vector(prefix + "linear1.bias", hidden);
        if (Has(prefix + "linear2.bias")) Vector(prefix + "linear2.bias", output);
        return output;
    }

    private void FusionBranch(string path, int width, int offset)
    {
        long hidden = Shape(path + offset + ".weight", 4)[0];
        Kernel(path + offset + ".weight", hidden, width, 1, 1);
        Kernel(path + (offset + 3) + ".weight", width, hidden, 1, 1);
        foreach (string suffix in new[] { ".running_mean", ".running_var", ".weight", ".bias" })
        {
            Vector(path + (offset + 1) + suffix, hidden);
            Vector(path + (offset + 4) + suffix, width);
        }
    }
}
