using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Model selection must fail before any worker receives a malformed component. The
    // descriptions are data at the same immutable revision as the checked tensor directory.
    private async Task ValidateDenoisingAsync(PipelineBundle bundle, HubReadPolicy policy, CancellationToken ct)
    {
        if (bundle.Layout?.Diffusion is not { Denoising: { } path } geometry) return;
        async Task<JsonElement> Component(string name)
        {
            var file = bundle.Files.SingleOrDefault(f => f.Name == name)
                ?? throw new NotSupportedException($"Missing diffusion description {name}.");
            var content = file.Content ?? await ReadFileAsync(Address(bundle, file), policy.MaxMetadataBytes, ct);
            var document = JsonSerializer.Deserialize<JsonElement>(content);
            return document.ValueKind == JsonValueKind.Object ? document :
                throw new NotSupportedException($"Invalid diffusion description {name}.");
        }

        var tensors = bundle.Index!.ToDictionary(t => t.Name, StringComparer.Ordinal);
        CheckText(await Component("text_encoder.config.json"), path, tensors);
        CheckVideo(await Component("transformer.config.json"), geometry, path);
        CheckAutoencoder(await Component("vae.config.json"), geometry, path.Decoder!, path.Encoder);
        CheckSchedule(await Component("scheduler_config.json"));
    }

    private static void CheckText(JsonElement text, DenoisingStack path, Dictionary<string, WeightSlice> tensors)
    {
        long buckets = tensors[DenoisingStack.Stack + "0" + DenoisingStack.Bias].Dimensions[0];
        if (Integer(text, "num_layers") != path.TextLayers || Integer(text, "d_model") != path.TextWidth ||
            Integer(text, "num_heads") != path.TextHeads ||
            path.TextLayers > 1 && text.TryGetProperty("scalable_attention", out var relative) &&
                relative.GetBoolean() == path.SharedBias ||
            Integer(text, "relative_attention_num_buckets", 32) != buckets ||
            Integer(text, "relative_attention_max_distance", 128) <= buckets / 4 ||
            !Positive(text, "layer_norm_epsilon", 1e-6) ||
            text.TryGetProperty("feed_forward_proj", out var feed) &&
            feed.GetString() is not ("gated-gelu" or "gated-silu" or "gated-relu" or "relu" or "gelu" or "gelu_new" or "silu"))
            throw new NotSupportedException("The text encoder description and its attention or feed-forward weights disagree.");
    }

    private static void CheckVideo(JsonElement model, DiffusionLayout layout, DenoisingStack path)
    {
        int depth = Integer(model, "attention_head_dim");
        int heads = Integer(model, "num_attention_heads");
        bool patches = model.TryGetProperty("patch_size", out var patch)
            ? patch.ValueKind == JsonValueKind.Array && patch.GetArrayLength() == 3 && patch[0].GetInt32() == 1 &&
                patch[1].GetInt32() == layout.PatchHeight && patch[2].GetInt32() == layout.PatchWidth
            : layout.PatchHeight == 2 && layout.PatchWidth == 2;
        if (!patches || depth < 6 || (depth & 1) != 0 || (long)depth * heads != path.Channels ||
            Integer(model, "num_layers") != path.Layers || Integer(model, "text_dim") != path.TextWidth ||
            Integer(model, "freq_dim", 256) != path.TimeWidth || (path.TimeWidth & 1) != 0 ||
            Integer(model, "in_channels") != layout.LatentChannels ||
            Integer(model, "out_channels", layout.LatentChannels, allowNull: true) != layout.LatentChannels ||
            !Positive(model, "eps", 1e-6))
            throw new NotSupportedException("The diffusion transformer dimensions disagree with the video patches or attention weights.");
        if (model.TryGetProperty("qk_norm", out var norm) && norm.GetString() != "rms_norm_across_heads" ||
            model.TryGetProperty("added_kv_proj_dim", out var conditioning) && conditioning.ValueKind != JsonValueKind.Null ||
            model.TryGetProperty("image_dim", out var image) && image.ValueKind != JsonValueKind.Null)
            throw new NotSupportedException("The video transformer requires a different attention or image-conditioning operator.");
    }

    private static void CheckAutoencoder(JsonElement codec, DiffusionLayout layout, VideoDecoder decoder, VideoEncoder? encoder)
    {
        int channels = layout.LatentChannels;
        if (Integer(codec, "z_dim") != channels || Integer(codec, "scale_factor_temporal", 4) != layout.TemporalScale ||
            Integer(codec, "scale_factor_spatial", 8) != layout.SpatialScale ||
            Integer(codec, "patch_size", 1, allowNull: true) != layout.OutputPatch ||
            !Statistics("latents_mean", false) || !Statistics("latents_std", true))
            throw new NotSupportedException("The video autoencoder has incompatible channel statistics or compression factors.");
        int blocks = codec.TryGetProperty("dim_mult", out var levels) ? levels.GetArrayLength() : 4;
        int layers = Integer(codec, "num_res_blocks", 2);
        bool residual = Enabled(codec, "is_residual");
        bool[]? downsample = codec.TryGetProperty("temperal_downsample", out var flags) ? flags.Deserialize<bool[]>() : null;
        if (blocks != decoder.Levels.Length || layers < 0 ||
            levels.ValueKind == JsonValueKind.Array && levels.EnumerateArray().Any(v => v.GetInt32() < 1) ||
            downsample != null && downsample.Length != blocks - 1 || decoder.Levels.Any(level =>
            level.Residuals != layers + 1L || level.Spatial && level.Shortcut != residual))
            throw new NotSupportedException("The video decoder blocks do not match the autoencoder description.");
        int factor = 1;
        for (int i = 0; i < decoder.Levels.Length; ++i)
        {
            if (decoder.Levels[i].Temporal) factor = checked(2 * factor);
            if (factor != VideoDecoder.TemporalScale(layout.TemporalScale, i + 1, downsample))
                throw new NotSupportedException("The video frame expansion does not match the declared temporal strides.");
            if (encoder == null) continue;
            var stage = encoder.Levels[i];
            long groups = stage.Input * (stage.Temporal ? 2L : 1L) * (stage.Spatial ? 4L : 1L);
            if (stage.Residuals != layers || residual && groups % stage.Channels != 0 ||
                downsample != null && stage.Temporal != (i < downsample.Length && downsample[i]))
                throw new NotSupportedException("The video encoder weights disagree with the reference-frame description.");
        }

        bool Statistics(string key, bool positive) =>
            codec.TryGetProperty(key, out var values) && values.ValueKind == JsonValueKind.Array &&
            values.GetArrayLength() == channels && values.EnumerateArray().All(v =>
                v.TryGetSingle(out var number) && float.IsFinite(number) && (!positive || number > 0));
    }

    private static void CheckSchedule(JsonElement schedule)
    {
        string? kind = schedule.TryGetProperty("_class_name", out var name) ? name.GetString() : null;
        bool multi = kind == "UniPCMultistepScheduler";
        if (!multi && kind != "FlowMatchEulerDiscreteScheduler" ||
            multi && (Integer(schedule, "solver_order", 2) is not (1 or 2) ||
                schedule.TryGetProperty("prediction_type", out var prediction) && prediction.GetString() != "flow_prediction") ||
            Integer(schedule, "num_train_timesteps", 1000) <= 1 ||
            !Positive(schedule, multi ? "flow_shift" : "shift", 1) || Enabled(schedule, "use_dynamic_shifting") ||
            Enabled(schedule, "use_beta_sigmas") || Enabled(schedule, "use_karras_sigmas") ||
            Enabled(schedule, "use_exponential_sigmas") || Enabled(schedule, "invert_sigmas") ||
            Enabled(schedule, "stochastic_sampling") || Enabled(schedule, "thresholding") ||
            schedule.TryGetProperty("shift_terminal", out var terminal) && terminal.ValueKind != JsonValueKind.Null)
            throw new NotSupportedException("The video scheduler requires an unsupported flow solver.");
    }

    private static bool Enabled(JsonElement source, string key) =>
        source.TryGetProperty(key, out var value) && value.GetBoolean();

    private static int Integer(JsonElement source, string key, int fallback = 0, bool allowNull = false) =>
        source.TryGetProperty(key, out var value) && (!allowNull || value.ValueKind != JsonValueKind.Null)
            ? value.GetInt32() : fallback;

    private static bool Positive(JsonElement source, string key, double fallback)
    {
        double value = source.TryGetProperty(key, out var field) ? field.GetDouble() : fallback;
        return double.IsFinite(value) && value > 0;
    }
}
