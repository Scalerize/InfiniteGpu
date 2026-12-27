using System;
using System.Threading;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Compare admitted schedules in units of the original graph, independently of
/// prices. A level can overlap work only on distinct eligible machines. This is a relative
/// planning estimate, not a duration, a quote or a change to the user's execution target.</summary>
internal readonly record struct PlacementCost(double CriticalWork, long PeakBytes, long StageBytes,
    long Feeds, long Exchanges, int Stages, int Concurrent, int BatchWidth)
{
    internal static PlacementCost Measure(PartitionGraph plan, StageBudget budget, CancellationToken token)
    {
        var window = new StageWindow(plan.Nodes[0].Analysis!);
        long peak = 0, stages = 0, feeds = 0, exchanges = 0;
        double critical = 0;
        int concurrent = 1;
        int batchWidth = OnnxCompilationDto.BatchWindow(budget.MaxAutoMicroBatches, plan.RootNodes.Count);
        foreach (var level in plan.ExecutionLevels.Values)
        {
            int breadth = level.Count == 1 ? 1 : budget.Concurrent(level);
            if (breadth == 0) throw new InvalidOperationException("No offered capacity fits this level.");
            concurrent = Math.Max(concurrent, breadth);
            double maximum = 0, sum = 0;
            foreach (var stage in level)
            {
                token.ThrowIfCancellationRequested();
                window.Measure(stage.StartNodeIndex, stage.EndNodeIndex);
                // Reserve distinct devices for simultaneous bands before estimating
                // how many independent copies of this stage could run concurrently.
                batchWidth = Math.Min(batchWidth, Math.Max(1, budget.Eligible(stage.EstimatedMemoryBytes,
                    stage.SerializedBytes, window.RemoteRuns) / breadth));
                peak = Math.Max(peak, stage.EstimatedMemoryBytes);
                stages = checked(stages + stage.SerializedBytes);
                feeds = checked(feeds + window.FeedBytes);
                exchanges = checked(exchanges + window.TransferBytes);
                maximum = Math.Max(maximum, window.Work);
                sum += window.Work;
            }
            critical += Math.Max(maximum, sum / breadth);
        }
        return new(critical, peak, stages, feeds, exchanges, plan.Nodes.Count, concurrent, batchWidth);
    }

    internal int AffordableBatches(StageBudget budget) => Stages > budget.MaximumStages ? 0 :
        (int)Math.Min(budget.MaxStageRuns / Stages, budget.MaximumTransferBytes / Math.Max(1L, StageBytes));

    internal double Score(OnnxGraph source, StageBudget budget, long originalBytes, int batches = 1)
    {
        if (batches > AffordableBatches(budget)) return double.PositiveInfinity;
        // Count all imported data once per recipient, and cross-provider intermediates
        // once more for the sender. Include extra work for slicing and reductions.
        int waves = 1 + (batches - 1) / BatchWidth;
        double service = CriticalWork * waves / Math.Max(1, source.TotalWork);
        double transfer = batches * ((double)StageBytes + Feeds + Exchanges) / Math.Max(1, originalBytes + source.ActivationVolume);
        double pressure = (double)PeakBytes / budget.Ceiling;
        return service + transfer + pressure + (double)Stages / budget.MaximumStages + (double)Stages * batches / budget.MaxStageRuns;
    }
}
