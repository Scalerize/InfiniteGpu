using System;
using System.Collections.Generic;
using System.Threading;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Explore input partitions only when the server granted a range of choices.
/// Each alternative goes through the same analysis, admission and independence proof as
/// an explicit plan. A smaller last batch must preserve every non-batch output axis.</summary>
internal sealed class AutomaticBatches(OnnxGraph source, IReadOnlyDictionary<string, TensorLayout> inputs,
    StageBudget budget, CancellationToken token, bool canReplicateInputs)
{
    internal PartitionGraph? Select(PartitionGraph? baseline, long sourceBytes)
    {
        MicroBatches.InputSet batch;
        try { batch = MicroBatches.Inspect(source, inputs, canReplicateInputs, token: token); }
        catch (NotSupportedException) { return baseline; }
        int maximum = (int)Math.Min(batch.Samples, budget.MaxAutoMicroBatches);
        if (maximum < 2) return baseline;

        var original = new StageWindow(source);
        original.Measure(0, source.Nodes.Length);
        long wire = Math.Max(original.WireBytes, sourceBytes);
        var best = baseline;
        double score = baseline == null ? double.PositiveInfinity :
            PlacementCost.Measure(baseline, budget, token).Score(source, budget, wire);
        int parallel = Math.Min(budget.Count, OnnxCompilationDto.BatchWindow(maximum, 1));
        int previous = 1;
        foreach (int upper in Counts(maximum))
        {
            // Larger counts do not add concurrency. They can still be necessary
            // if a single example would otherwise exceed a stage's reservation.
            if (upper > parallel && double.IsFinite(score)) break;
            int first = previous + 1;
            previous = upper;
            // Probe the smallest rows in this interval with the least restrictive
            // quotas. If replaying the weights or stages that often is too expensive,
            // retry the exact affordable width with its own shapes and peak. A jump
            // from 8 to 16 batches must not skip the only legal width, e.g. 9.
            int low = first, high = upper;
            for (int count = upper; low <= high;)
            {
                token.ThrowIfCancellationRequested();
                PartitionGraph? candidate;
                try
                {
                    var (graph, scaled) = batch.Partition(count, token);
                    candidate = OnnxPartitionerService.Fit(graph, scaled, budget.ForBatches(first),
                        0, sourceBytes, token, count, false);
                }
                catch (Exception error) when (error is NotSupportedException or ArgumentException)
                {
                    // A lower dimension bound can reject the final, shortest batch.
                    high = count - 1;
                    count = (low + high) / 2;
                    continue;
                }
                if (candidate == null)
                {
                    low = count + 1;
                    count = (low + high + 1) / 2;
                    continue;
                }
                var cost = PlacementCost.Measure(candidate, budget, token);
                int affordable = cost.AffordableBatches(budget);
                if (affordable < count)
                {
                    count = high = affordable;
                    continue;
                }
                double value = cost.Score(source, budget, wire, count);
                if (value >= score) break;
                candidate.MicroBatchCount = count;
                candidate.SliceInputNames = batch.SliceInputNames;
                best = candidate;
                score = value;
                break;
            }
        }
        return best;
    }

    private static IEnumerable<int> Counts(int maximum)
    {
        // Even a single PC can need three smaller batches to fit. Try every width
        // in a scheduling window before probing much larger counts geometrically.
        int window = OnnxCompilationDto.BatchWindow(maximum, 1);
        for (int count = 2; count <= window; count++) yield return count;
        for (int count = 2 * window; count < maximum; count *= 2) yield return count;
        if (maximum > window) yield return maximum;
    }
}
