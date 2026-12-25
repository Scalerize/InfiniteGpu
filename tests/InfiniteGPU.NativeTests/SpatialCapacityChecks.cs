using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

/// <summary>Exercise the scheduler on immutable model metadata without allocating any tensor.
/// Memory limits describe usable RAM, after the PC has reserved space for its other processes.</summary>
internal static class SpatialCapacityChecks
{
    private const long MiB = 1L << 20;

    internal static void Run(PipelineLayout source, JsonElement options, PipelineRuntimeLimits limits)
    {
        Test(source, options, limits, limits.MaxImagePixels);
        const long sample = 640L * 480;
        if (sample < limits.MaxImagePixels) Test(source, options, limits, sample);
    }

    private static void Test(PipelineLayout source, JsonElement options, PipelineRuntimeLimits limits, long pixels)
    {
        var layout = source.WithAllocationMargin(options.GetProperty("AllocationMarginPercent").GetInt32());
        long runtime = options.GetProperty("RuntimeMiB").GetInt64() * MiB;
        int maximum = options.GetProperty("MaxStages").GetInt32();
        var model = layout.Network.Spatial!;
        const long imageBytes = MiB;
        long disk = (limits.MaxOutputMiB + 2L * limits.MaxActivationMiB) * MiB;
        long[] Workspace(int rows) => model.Workspace(rows, limits.MaxOutputMiB, pixels, imageBytes,
            layout.Blocks[0].Resident);
        var full = Workspace(limits.PrefillChunkTokens);
        var minimum = Workspace(1);
        if (minimum.Where((n, i) => n > full[i]).Any()) throw new InvalidDataException("Non-monotone tile budget.");
        long weights = layout.Blocks.Sum(b => b.Resident);
        Console.WriteLine($"Model {weights / (double)MiB:F1} MiB after margin, runtime {runtime / MiB} MiB, " +
            $"input {imageBytes / MiB} MiB, {pixels} pixels, scratch {full.Max() / (double)MiB:F1} MiB.");
        Peak("Image", 0, model.Image.Blocks);
        Peak("Flow", model.Image.Blocks, model.DecoderStart);
        Peak("Decoder", model.DecoderStart, model.Blocks);
        foreach (var (first, second) in new[] { (1080, 1062), (768, 640), (640, 544), (576, 512), (512, 448),
            (480, 416), (448, 384), (416, 352), (400, 336), (384, 320) })
        {
            PipelineDevice[] pcs = [Device(first), Device(second)];
            var planner = new DevicePlanner(layout, runtime, full, pcs, disk, imageBytes);
            TiledPlan plan;
            var generation = new GenerationBudget(layout.Network.Positions, 1, limits.PrefillChunkTokens);
            long? Transfer(int block) => model.TransferBytes(block, limits.MaxOutputMiB);
            try
            {
                plan = planner.PlanWithTiles(0, 0, maximum, 1, generation, Workspace, Transfer);
            }
            catch (StageCapacityException failure)
            {
                Console.WriteLine($"{first}+{second} MiB cannot fit block {failure.Block + 1}, " +
                    $"minimum {failure.Stage.MemoryBytes / (double)MiB:F2} MiB.");
                continue;
            }
            var result = plan.Stages;
            if (first == 1080 && pixels == 640L * 480 && plan.PrefillChunkTokens == limits.PrefillChunkTokens &&
                result.All(stage => stage.StreamFromBytes == 0))
            {
                var previous = planner.PlanWithTiles(0, 0, maximum, 1, generation, Workspace);
                CheckWeightLifetimes(planner, layout, limits, maximum, previous.Stages, full, runtime, true);
                if (previous.Stages.Length != result.Length)
                {
                    var old = planner.Estimate(previous, generation.PromptTokens, Transfer)!.Value;
                    var selected = planner.Estimate(plan, generation.PromptTokens, Transfer)!.Value;
                    if (old.Seconds <= selected.Seconds || old.Transferred <= selected.Transferred ||
                        previous.Stages.Select(s => s.PreferredDevice).Except(result.Select(s => s.PreferredDevice)).Any())
                        throw new InvalidDataException("A viable stage split changed with no predicted benefit.");
                    Console.WriteLine($"Estimated {old.Seconds:F2}s -> {selected.Seconds:F2}s, " +
                        $"{old.Transferred} -> {selected.Transferred} B in {result.Length} grouped stages.");
                    CheckWeightLifetimes(planner, layout, limits, maximum, result, full, runtime, false);
                }
            }
            int next = 0;
            long transfers = 0;
            var loads = new int[pcs.Length];
            foreach (var placement in result)
            {
                var stage = placement.Stage;
                int pc = Array.FindIndex(pcs, device => device.Id == placement.PreferredDevice);
                long stageDisk = checked(stage.DownloadBytes + disk + (stage.Range.Start == 0 ? imageBytes : 0));
                if (pc < 0 || !pcs[pc].Fits(stage.MemoryBytes, stageDisk) ||
                    stage.Range.Start != next || stage.Range.End <= next || stage.Range.End > model.Blocks ||
                    stage.DownloadBytes != layout.MetadataBytes + layout.Blocks[stage.Range.Start..stage.Range.End].Sum(b => b.Transfer))
                    throw new InvalidDataException("The scheduler overcommitted a geometry worker.");
                long boundary = model.TransferBytes(stage.Range.End - 1, limits.MaxOutputMiB);
                if (boundary > (long)limits.MaxActivationMiB << 20) throw new InvalidDataException("Oversized boundary.");
                transfers += boundary;
                next = stage.Range.End;
                loads[pc]++;
            }
            if (next != model.Blocks || result.Sum(s => s.Stage.DownloadBytes - layout.MetadataBytes) !=
                layout.Blocks.Sum(block => block.Transfer))
                throw new InvalidDataException("Incomplete stage coverage.");
            int attention = model.Image.Blocks + 1;
            long threshold = result.Single(s => s.Stage.Range.Start <= attention && s.Stage.Range.End > attention).StreamFromBytes;
            Console.WriteLine($"{first}+{second} MiB, tile {plan.PrefillChunkTokens}, {result.Length} stages ({string.Join('+', loads)}), " +
                $"peak {result.Max(s => s.Stage.MemoryBytes) / (double)MiB:F2} MiB, {result.Count(s => s.StreamFromBytes > 0)} streamed, " +
                $"{transfers / (double)MiB:F2} MiB activation bounds, first joint attention streams from {threshold} bytes.");
        }

        static PipelineDevice Device(int memory) => new(new Guid(memory, 0, 0, new byte[8]), memory * MiB, 64L << 30, 20, 100, 8, false);

        void Peak(string name, int first, int end)
        {
            long all = 0, tiled = 0;
            for (int i = first; i < end; i++)
            {
                long common = runtime + layout.MetadataBytes + layout.Blocks[i].Resident;
                all = Math.Max(all, common + full[i]);
                tiled = Math.Max(tiled, common + minimum[i]);
            }
            Console.WriteLine($"{name} peak at {limits.PrefillChunkTokens}/1 rows {all / (double)MiB:F2}/{tiled / (double)MiB:F2} MiB.");
        }
    }

    private static void CheckWeightLifetimes(DevicePlanner planner, PipelineLayout layout, PipelineRuntimeLimits limits,
        int maximum, DeviceStage[] result, long[] workspace, long runtime, bool unchanged)
    {
        var old = planner.Plan(0, 0, maximum, 1, new(layout.Network.Positions, 1, limits.PrefillChunkTokens));
        if (unchanged && old.Length != result.Length) throw new InvalidDataException("A viable stage split changed.");
        var model = layout.Network.Spatial!;
        int volume = model.DecoderStart + model.Decoder.VoxelBlocks;
        int points = model.DecoderStart + model.Decoder.PointStart;
        for (int i = 0; i < result.Length; ++i)
        {
            var placement = result[i];
            var stage = placement.Stage;
            int start = stage.Range.Start, end = stage.Range.End;
            long released = 0;
            if (result.Length > 1)
            {
                var groups = Enumerable.Range(start, end - start).GroupBy(block => block < model.DecoderStart ? block :
                    block < volume ? model.DecoderStart : block < points ? volume : points);
                released = layout.Blocks[start..end].Sum(w => w.Resident) -
                    groups.Max(group => group.Sum(block => layout.Blocks[block].Resident));
            }
            long direct = checked(runtime + layout.MetadataBytes + workspace[start..end].Max() +
                layout.Blocks[start..end].Sum(w => w.Resident));
            if (stage.MemoryBytes + released != direct ||
                unchanged && old[i] != (placement with { Stage = stage with { MemoryBytes = direct } }))
                throw new InvalidDataException("Incorrect component lifetime or changed device preference.");
            if (released == 0) continue;
            long room = Math.Min(placement.MemoryLimit - stage.MemoryBytes, (long)limits.MatrixWorkspaceMiB << 20);
            long extra = limits.MatrixRelativeTolerance > 0
                ? layout.MatrixWorkspace(stage.Range, layout.Network.Positions, room) : 0;
            long limit = stage.MemoryBytes + extra;
            Console.WriteLine($"Stage {i} [{start},{end}), saved {released / (double)MiB:F2} MiB, " +
                $"matrix {extra / (double)MiB:F2} MiB, total {limit / (double)MiB:F2} MiB, ceiling {(limit + MiB - 1) / MiB} MiB.");
        }
    }
}
