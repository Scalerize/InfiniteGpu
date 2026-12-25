using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.DispatchTests;

internal static class TextScheduleChecks
{
    private const long MiB = 1L << 20;
    internal static void Verify()
    {
        const string task = "sentence-similarity";
        var encoder = new TextEncoderGeometry(0, false, TextPositionBias.None);
        var model = new PipelineNetwork(PipelineFamily.Encoder, 6, 512, 2048, 8, 4096) { TextEncoder = encoder };
        var layout = new PipelineLayout(model, Enumerable.Repeat(new BlockFootprint(64 * MiB, 64 * MiB), model.Blocks)
            .ToArray(), default, 1024);
        var bundle = new PipelineBundle("local/fixture", new string('d', 40), task, "", "", [])
            { Network = model, Layout = layout };
        var definition = new TemplateDefinition("huggingface", bundle.Repository, [], [], bundle.Revision, task,
            WorkerCount: 2, Partitioning: new PartitioningOptionsDto { Enabled = true, MicroBatchCount = 4 });
        var request = new Dictionary<string, JsonElement>
        {
            ["text"] = JsonSerializer.SerializeToElement(new string('t', 8200)),
            ["other"] = JsonSerializer.SerializeToElement(new string('s', 2049))
        };
        var inputs = new BoundInputs([request], 0);
        var policy = new PipelineLimits
        {
            RuntimeMiB = 128, MaxEmbeddingTokens = 65536, MaxParallelWindows = 8, PrefillChunkTokens = 256,
            MatrixWorkspaceMiB = 0, AllocationMarginPercent = 0, MaxActivationMiB = 32
        };

        PipelineSchedule Place(int ram, int limit)
        {
            PipelineDevice Pc() => new(Guid.NewGuid(), ram * MiB, 1L << 34, 20, 200, 8, true);
            return PipelineSchedule.Create(definition, inputs, bundle, policy with { MaxActivationMiB = limit }, [Pc(), Pc()]);
        }

        var split = Place(304, 32);
        var local = Place(1024, 1);
        if (split.Stages.Length <= 2 || split.MaxWindows != 4 || split.PeakBytes > 304 * MiB ||
            split.ExecutionLimits.PrefillChunkTokens is < 1 or >= 256 || split.ExecutionLimits.MaxEmbeddingTokens != 65536 ||
            local.Stages.Length != 1 || local.MaxWindows != 1)
            throw new InvalidDataException("Encoder scheduling changed its context or violated an assigned budget.");
        Console.WriteLine($"PASS text encoder: {split.Stages.Length} stages, {split.MaxWindows} windows, " +
            $"attention tile 256 to {split.ExecutionLimits.PrefillChunkTokens}, context {model.Positions}. " +
            "An oversized link collapses to a local run.");
        try { Place(304, 1); }
        catch (AdmissionException e) when (e.Status == 422 && e.Message.Contains("MaxActivationMiB", StringComparison.Ordinal))
        { return; }
        throw new InvalidDataException("Oversized text activations must not be assigned.");
    }
}
