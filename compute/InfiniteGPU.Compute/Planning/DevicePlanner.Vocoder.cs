namespace InfiniteGPU.Compute.Planning;

public sealed partial class DevicePlanner
{
    /// <summary>Prefer a local predicted timeline when it fits. Once durations are known, the
    /// decoder may be much wider than the text, making optional transfers needlessly costly.</summary>
    public TiledPlan PlanVocoder(long target, int requested, int maxStages, GenerationBudget generation,
        Func<int, long[]> workspaceFor)
    {
        if (layout.Network.Vocoder.Bands is not { } bands || layout.Tied != default || layout.Feedback != null)
            throw new InvalidOperationException("Missing vocoder band dimensions.");
        int duration = layout.Blocks.Length - bands.Length;
        if (requested <= duration + 1 && (devices.Length > 0 || target > 0))
        {
            var combined = layout with
            {
                Blocks = [.. layout.Blocks[..duration], layout.Blocks[duration..].Aggregate((a, b) => a + b)],
                Projections = layout.Projections.Where(p => p.Block < duration).ToArray()
            };
            long[] Local(long[] values) => [.. values[..duration], values[duration..].Max()];
            var local = new DevicePlanner(combined, runtime, Local(workspace), devices, scratchDisk, inputDisk);
            try
            {
                var plan = local.PlanWithTiles(target, requested, maxStages, 1, generation, tile => Local(workspaceFor(tile)));
                var last = plan.Stages[^1];
                var range = last.Stage.Range;
                plan.Stages[^1] = last with
                {
                    Stage = last.Stage with { Range = new(range.Start, layout.Blocks.Length - range.Start) }
                };
                return plan;
            }
            catch (InvalidOperationException failure) when (failure is StageCapacityException or StageLimitException)
            {
                // A smaller worker can take just a flow, projection or upsampling level.
            }
        }
        return PlanWithTiles(target, requested, maxStages, 1, generation, workspaceFor);
    }
}
