using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal static class TensorSectionScenarios
{
    private const long GB = 1_000_000_000;

    internal static void Verify()
    {
        const string task = "feature-extraction";
        const int width = 49152, heads = 384, expansion = 130560;
        var network = new PipelineNetwork(PipelineFamily.Encoder, 1, width, expansion, heads, 32)
            { TextEncoder = new(0, false, TextPositionBias.None) };
        var tensors = new List<WeightSlice>();
        long offset = 4096;
        Add("bert.embeddings.word_embeddings.weight", 256, width);
        const string prefix = "bert.encoder.layer.0.";
        foreach (var name in new[] { "attention.self.query", "attention.self.key", "attention.self.value", "attention.output.dense" })
            Add(prefix + name + ".weight", width, width);
        Add(prefix + "intermediate.dense.weight", expansion, width);
        Add(prefix + "output.dense.weight", width, expansion);
        Add(prefix + "output.dense.bias", width);
        Add(prefix + "attention.output.dense.bias", width);
        var layout = network.Measure(tensors, 4096);
        Require(layout.Blocks.Length == 3 && layout.Blocks[1].Resident is > 89 * GB and < 91 * GB &&
            layout.Blocks[^1] == default && layout.TensorUnits(1, true) == heads);
        var bundle = new PipelineBundle("local/bert", "pinned", task, "bert", "test", [])
        {
            Network = network, Program = new("bert", [task]), Layout = layout, Index = tensors.ToArray()
        };
        var template = new TemplateDefinition("huggingface", bundle.Repository, [], [], Pipeline: task);
        var inputs = new BoundInputs([new() { ["text"] = JsonSerializer.SerializeToElement("short input") }], 0);
        var limits = new PipelineLimits
        {
            PrefillChunkTokens = 16, MaxActivationMiB = 64, RuntimeMiB = 64, AllocationMarginPercent = 0,
            MaxStages = 32, MaxStageRuns = 64, MatrixWorkspaceMiB = 0
        };
        var offers = new[] { Device(30), Device(30), Device(10), Device(30) };
        var plan = Plan(offers);
        Require(plan.Preferences.Distinct().Count() == 4);
        Check(plan, offers);
        Check(Plan([offers[0]]), [offers[0]]);
        Check(Plan([offers[0] with { SupportsTensorSections = false }, offers[1]]), [offers[1]]);
        var whole = PipelineSchedule.Create(template, inputs, bundle, limits, [Device(120)]);
        Require(whole.Stages is [{ Tensor: null }]);
        Reject(() => Plan([offers[0] with { SupportsTensorSections = false }]));
        Reject(() => PipelineSchedule.Create(template, inputs, bundle, limits with { MaxStages = 3 }, offers));
        Reject(() => PipelineSchedule.Create(template, inputs, bundle, limits with { MaxActivationMiB = 1 }, offers));
        Reject(() => Plan([offers[0] with { DiskBytes = 1 }]));
        var malformed = plan.Stages.ToArray();
        malformed[2] = malformed[2] with { Tensor = malformed[2].Tensor! with { First = 1 } };
        Reject(() => new PipelinePartition(malformed).ValidateStages());
        Console.WriteLine($"PASS tensor encoder {layout.Blocks[1].Resident / (double)GB:F3} GB, " +
            $"{plan.Stages.Length} successive stages, single and mixed providers, empty pooling, activation and disk limits.");

        void Check(PipelineSchedule placed, PipelineDevice[] eligible)
        {
            var partition = new PipelinePartition(placed.Stages);
            Require(partition.ValidateStages() == 3);
            Require(placed.Stages[0].First == 0 && placed.Stages[^1].First == 2);
            long downloaded = 0;
            for (int i = 0; i < placed.Stages.Length; i++)
            {
                var stage = placed.Stages[i];
                var device = eligible.Single(d => d.Id == placed.Preferences[i]);
                Require(stage.MemoryBytes <= device.MemoryBytes && stage.DownloadBytes <= device.DiskBytes);
                if (stage.Tensor is not { } slice) continue;
                var bytes = layout.TensorBytes(1, new(slice.Attention, slice.First, slice.Count, slice.Total));
                Require(stage.First == 1 && stage.Count == 1 && stage.StreamFromBytes == 0 &&
                    stage.DownloadBytes == bytes.Transfer + layout.MetadataBytes && stage.MemoryBytes >= bytes.Resident);
                downloaded += bytes.Transfer;
            }
            Require(downloaded == layout.Blocks[1].Transfer);
        }

        PipelineSchedule Plan(PipelineDevice[] devices) => PipelineSchedule.Create(template, inputs, bundle, limits, devices);
        static PipelineDevice Device(int gb) => new(Guid.NewGuid(), gb * GB, gb * GB, 15, 500, 4, false)
            { SupportsTensorSections = true };
        void Add(string name, params long[] dimensions)
        {
            long bytes = dimensions.Aggregate(4L, (n, d) => checked(n * d));
            tensors.Add(new(name, "model.safetensors", offset, bytes, "F32", dimensions));
            offset += bytes;
        }
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception ex) when (ex is AdmissionException or InvalidDataException) { return; }
        throw new InvalidOperationException("An invalid encoder section was admitted.");
    }
}
