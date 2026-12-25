namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    internal PipelineNetwork ForPyramidTask(string task)
    {
        var full = Pyramid ?? throw new InvalidDataException("Missing pyramid geometry.");
        var selected = task switch
        {
            "image-feature-extraction" => full with { Fusion = 0, Classes = 0, ClassificationChannels = 0 },
            "image-segmentation" when full.Fusion > 0 => full with { ClassificationChannels = 0 },
            "image-classification" when full.ClassificationChannels != 0 => full with { Fusion = 0, Classes = 0 },
            _ => throw new InvalidDataException("Missing pyramid output.")
        };
        return selected == full ? this : this with
        {
            Pyramid = selected, Layers = selected.Blocks - 2,
            RemovedImageHead = selected.Blocks < full.Blocks ? full.Blocks - 1 : null
        };
    }

    private int PyramidBlock(string name, SpatialPyramid geometry)
    {
        if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) return Unused;
        if (name.StartsWith("decode_head.", StringComparison.Ordinal))
            return geometry.Fusion > 0 ? Blocks - 1 : Unused;
        if (name is "classifier.weight" or "classifier.bias")
            return geometry.ClassificationChannels != 0 ? Blocks - 1 : Unused;
        if (Layer(name, "encoder.patch_embeddings.") is int patch) return geometry.Index(patch);
        if (Layer(name, "encoder.layer_norm.") is int norm) return geometry.Index(norm) + geometry.Depths[norm];
        if (Layer(name, "encoder.block.") is int level)
            return checked(geometry.Index(level) + 1 + Layer(name, $"encoder.block.{level}.")!.Value);
        if (Layer(name, "stages.") is int group)
        {
            int offset = geometry.Index(group);
            if (Layer(name, "blocks.") is int block) return checked(offset + 1 + block);
            return name.Contains(".patch_embeddings.", StringComparison.Ordinal) ? offset : offset + geometry.Depths[group];
        }
        return Unused;
    }
}
