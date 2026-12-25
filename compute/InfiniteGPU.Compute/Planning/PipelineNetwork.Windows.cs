namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    private int WindowBlock(string name, WindowGeometry windows)
    {
        if (windows.Image != null) return windows.ImageBlock(name);
        if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal) ||
            name.EndsWith(".position_ids", StringComparison.Ordinal) ||
            name.EndsWith(".token_type_ids", StringComparison.Ordinal)) return Unused;
        if (windows.TextOnly)
        {
            if (name.StartsWith("text_model.embeddings.", StringComparison.Ordinal)) return 0;
            if (Layer(name, "text_model.encoder.layer.") is int layer) return checked(1 + layer);
            return name.StartsWith("text_model.pooler.", StringComparison.Ordinal) ||
                name.StartsWith("text_projection.", StringComparison.Ordinal) ? Blocks - 1 : Unused;
        }
        if (windows.Acoustic && (name == "logit_scale_t" || !windows.WithText &&
            (name.StartsWith("text_", StringComparison.Ordinal) || name.StartsWith("logit_", StringComparison.Ordinal))))
            return Unused;
        if (Layer(name, windows.Groups) is int group)
        {
            int start = windows.Index(group);
            int index = Layer(name, ".blocks.") ?? windows.Depths[group] - 1;
            return checked(start + index);
        }
        if (windows.WithText)
        {
            if (Layer(name, "text_model.encoder.layer.") is int text) return checked(VisualLayers + 2 + text);
            if (name.StartsWith("text_model.embeddings.", StringComparison.Ordinal) ||
                name.StartsWith("audio_projection.", StringComparison.Ordinal) ||
                name.StartsWith(windows.Root + "norm.", StringComparison.Ordinal)) return VisualLayers + 1;
            if (name.StartsWith("text_", StringComparison.Ordinal) || name.StartsWith("logit_", StringComparison.Ordinal))
                return Blocks - 1;
        }
        if (name.StartsWith(windows.Root + "embeddings.", StringComparison.Ordinal) ||
            name.StartsWith(windows.Root + "patch_embed.", StringComparison.Ordinal) ||
            name.StartsWith(windows.Root + "batch_norm.", StringComparison.Ordinal)) return 0;
        return Blocks - 1;
    }
}
