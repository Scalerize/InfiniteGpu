namespace InfiniteGPU.Compute.Planning;

/// <summary>Token feedback must stay inside one lease on a one-way activation chain.</summary>
public sealed record AutoregressiveTail(int FirstBlock, TransformerShape Decoder, int MediaTokens)
{
    internal int AllocationMarginPercent { get; init; }

    internal long Estimate(GenerationBudget generation, long runtime, bool stream = false)
    {
        int input = Math.Min(Decoder.Context, checked(generation.PromptTokens + MediaTokens));
        int context = Math.Min(Decoder.Context, checked(input + generation.MaxNewTokens - 1));
        var job = new Workload(context, Math.Min(input, generation.PrefillChunkTokens), InferenceOnly: true,
            RuntimeBytes: Math.Max(1, runtime)) { StreamWeights = stream };
        long working = PipelinePlanner.EstimateBytes(Decoder, job, new(0, Decoder.Layers)) - job.RuntimeBytes;
        return checked(working + (long)Math.Ceiling(working * (decimal)AllocationMarginPercent / 100));
    }
}

public readonly record struct GenerationBudget(int PromptTokens, int MaxNewTokens, int PrefillChunkTokens)
{
    public int Labels { get; init; }
}

public sealed partial class DevicePlanner
{
    // A single-token request can still be split across independent decoder blocks.
    // An atomic decoder, on the other hand, owns the whole suffix even for a single token.
    private bool RequiresTail(GenerationBudget generation) => layout.Feedback is { } tail &&
        (generation.MaxNewTokens > 1 || tail.FirstBlock == layout.Blocks.Length - 1);

    private DeviceStage[] PlanFeedback(AutoregressiveTail tail, GenerationBudget generation,
        int requested, int maxStages, int windows, bool stream = false)
    {
        int first = tail.FirstBlock;
        if ((uint)first >= layout.Blocks.Length || generation.PromptTokens < 1 || generation.PrefillChunkTokens < 1 ||
            layout.Tied != default || workspace.Length != layout.Blocks.Length)
            throw new ArgumentException("Invalid feedback interval.");
        // Collapse the suffix for scheduling only. The worker must receive its original complete block range.
        var blocks = layout.Blocks[..(first + 1)];
        var scratch = workspace[..(first + 1)];
        long transfer = layout.Blocks.Skip(first).Sum(b => b.Transfer);
        blocks[first] = new(tail.Estimate(generation, runtime, stream), transfer);
        // Keep the text tokenizer / incoming media allocation alive while generating.
        scratch[first] = Math.Max(workspace[first], workspace[^1]);
        var compact = layout with
        {
            Blocks = blocks, Feedback = null,
            Projections = layout.Projections.Where(p => p.Block < first).ToArray()
        };
        var planner = new DevicePlanner(compact, runtime, scratch, devices, scratchDisk, inputDisk);
        var plan = stream ? planner.PlanProjections(requested, maxStages, windows)
            : planner.PlanBlocks(requested, maxStages, windows);
        var final = plan[^1];
        var range = final.Stage.Range;
        long memory = final.Stage.MemoryBytes;
        if (stream)
        {
            // An oversized encoder alone may have triggered the fallback. Reuse the selected
            // device and the existing cut, retaining the repeatedly used decoder if it fits.
            long resident = checked(memory - blocks[first].Resident + tail.Estimate(generation, runtime));
            if (resident <= final.MemoryLimit)
            {
                memory = resident;
                stream = false;
            }
        }
        plan[^1] = final with
        {
            Stage = final.Stage with { Range = new(range.Start, layout.Blocks.Length - range.Start), MemoryBytes = memory },
            StreamFromBytes = stream ? Models.ProjectionTiles.All : final.StreamFromBytes
        };
        return plan;
    }
}
