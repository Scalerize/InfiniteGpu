namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Cost the exact prefix computed a second time. A large peer in a constrained
    // cohort may keep all of its activations even if another peer has to replay.
    private static long RecomputedElements(TransformerShape model, Workload job, LayerRange layers, long capacity)
    {
        if (!job.CheckpointActivations || layers.Count == 1) return 0;
        int group;
        if (job.AdaptCheckpointGroups)
            _ = Footprint(model, job, layers, capacity, out group);
        else group = CheckpointLayers(model, job, layers);
        return group == layers.Count ? 0 : model.LayerElements(new(layers.Start, layers.Count - group));
    }

    private static PlacementAttempt AssignGroups(TransformerShape model, Workload job,
        IReadOnlyList<WorkerOffer> offers, PipelinePlacement placement)
    {
        var stages = new StagePlacement[placement.Stages.Count];
        var pattern = new char[model.Layers];
        bool changed = false;
        for (int i = 0; i < stages.Length; i++)
        {
            var stage = placement.Stages[i];
            var layers = stage.Layers;
            long capacity = offers.First(o => o.Id == stage.Worker).MemoryBytes;
            long peak = Footprint(model, job, layers, capacity, out int group);
            if (peak > capacity) throw new InvalidOperationException("Layer replay exceeded the placement budget.");
            changed |= group != CheckpointLayers(model, job, layers);
            stages[i] = stage with { PeakBytes = peak };
            var selected = pattern.AsSpan(layers.Start, layers.Count);
            selected[..^group].Fill('r');
            selected[^group..].Fill('k');
        }
        return changed ? new(job with { CheckpointPattern = new string(pattern) }, placement with { Stages = stages })
            : new(job, placement);
    }
}
