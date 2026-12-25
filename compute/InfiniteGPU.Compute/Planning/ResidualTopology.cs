namespace InfiniteGPU.Compute.Planning;

/// <summary>Infer the number and type of residual blocks from a pinned weight index.</summary>
public static class ResidualTopology
{
    public const string Backbone = "model.backbone.conv_encoder.model.";

    public static int GroupCount(IEnumerable<string> names)
    {
        const string prefix = Backbone + "layer";
        var stages = new HashSet<int>();
        foreach (var name in names)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var suffix = name.AsSpan(prefix.Length);
            int separator = suffix.IndexOf('.');
            if (separator <= 0 || !int.TryParse(suffix[..separator], out int stage) || stage <= 0)
                throw new InvalidDataException("Invalid residual stage name.");
            stages.Add(stage);
        }
        if (stages.Count == 0 || stages.Count != stages.Max())
            throw new InvalidDataException("Missing residual stages.");
        return stages.Count;
    }

    public static (int Depth, bool Bottleneck) ReadGroup(IEnumerable<string> names, int index)
    {
        string prefix = $"{Backbone}layer{index + 1}.";
        int depth = 0, middle = 0, bottleneck = 0;
        foreach (var name in names)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (name.EndsWith(".conv1.weight", StringComparison.Ordinal)) depth++;
            if (name.EndsWith(".conv2.weight", StringComparison.Ordinal)) middle++;
            if (name.EndsWith(".conv3.weight", StringComparison.Ordinal)) bottleneck++;
        }
        if (depth == 0 || middle != depth || bottleneck != 0 && bottleneck != depth)
            throw new InvalidDataException("Incomplete residual group.");
        return (depth, bottleneck != 0);
    }
}
