using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Vision;

internal static class VisualStages
{
    // Pinned plans made before feature-only routing include the classification
    // stage. Accept either complete plan, never an arbitrary prefix of the stack.
    internal static int OutputBlock(this StageContext stage, int blocks, int featureBlocks)
    {
        if (stage.Parameters.Partition is not { } partition) return blocks - 1;
        var terminal = partition.Stages[^1];
        int scheduled = checked(terminal.First + terminal.Count);
        if (scheduled != blocks && (scheduled != featureBlocks ||
            stage.Task is not ("image-feature-extraction" or "video-feature-extraction")) ||
            stage.Start < 0 || stage.End <= stage.Start || stage.End > scheduled ||
            stage.Last != (stage.End == scheduled))
            throw new InvalidDataException("Invalid visual output partition.");
        return scheduled - 1;
    }
}
