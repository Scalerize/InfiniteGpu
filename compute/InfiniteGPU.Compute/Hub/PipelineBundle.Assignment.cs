namespace InfiniteGPU.Compute.Hub;

public sealed partial record PipelineBundle
{
    /// <summary>A pending feature extraction may have been scheduled with the
    /// complete head. Match the exact pinned layout, never an arbitrary prefix.</summary>
    public PipelineBundle ForAssignment(string task, int maxNewTokens, int? plannedBlocks)
    {
        var current = ForTask(task, maxNewTokens);
        if (plannedBlocks == null || current.Network?.Blocks == plannedBlocks) return current;
        if (Network is { } full && full.Blocks == plannedBlocks && current.Network is { } encoder &&
            encoder.Blocks < full.Blocks && (task switch
            {
                "image-feature-extraction" => encoder.RemovedImageHead == full.Blocks - 1,
                "video-feature-extraction" => full.PatchVideo is { Classes: > 0 } video &&
                    encoder.PatchVideo == video.Features(),
                "feature-extraction" or "sentence-similarity" => full.SequenceTables is { EncoderOnly: false } tables &&
                    encoder.SequenceTables == (tables with { EncoderOnly = true }),
                _ => false
            }))
            return this;
        throw new InvalidDataException("Stage layout does not match the pinned model and task.");
    }
}
