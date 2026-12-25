using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class WeightPhasePlan
{
    // Crossing a file boundary while replaying a checkpoint can force a ping-pong:
    // load its first group for replay, its second for the last projection, and
    // both again in reverse. Prefer whole checkpoints when they fit in the
    // same number of files as the greedy forward-only layout.
    private static bool[]? CheckpointCuts(TransformerShape model, Workload job, LayerRange layers,
        List<Unit> deferred, long room)
    {
        if (!job.Training || !job.CheckpointActivations || deferred.Count < 2) return null;
        int size = PipelinePlanner.CheckpointLayers(model, job, layers);
        if (size == layers.Count) return null;
        var index = Index(model, job, layers);
        var cuts = new bool[deferred.Count];
        int start = 0, naturalCuts = 0, alignedCuts = 0;
        long greedy = 0, aligned = 0;
        int end = layers.End - (layers.Count - 1) / size * size;
        while (end <= layers.End)
        {
            int boundary = index.TensorCount(layers.Start, end);
            long block = 0;
            int first = start;
            while (start < deferred.Count && deferred[start].Start < boundary)
            {
                long bytes = deferred[start].Bytes;
                if (bytes > room)
                {
                    // This matrix has its own row intervals in both layouts.
                    // Neither can reuse an ordinary file across the intervals.
                    Pack(first, block);
                    first = ++start;
                    block = aligned = greedy = 0;
                    continue;
                }
                // A large embedding or vocabulary projection may use a whole file
                // by itself. Split this checkpoint only, retaining the others.
                if (bytes > room - block)
                {
                    Pack(first, block);
                    first = start;
                    block = 0;
                }
                start++;
                block += bytes;
                if (bytes > room - greedy)
                {
                    naturalCuts++;
                    greedy = 0;
                }
                greedy += bytes;
            }
            Pack(first, block);
            end += size;
        }
        return start == deferred.Count && alignedCuts <= naturalCuts ? cuts : null;

        void Pack(int first, long block)
        {
            if (block > room - aligned)
            {
                cuts[first] = true;
                alignedCuts++;
                aligned = 0;
            }
            aligned += block;
        }
    }
}
