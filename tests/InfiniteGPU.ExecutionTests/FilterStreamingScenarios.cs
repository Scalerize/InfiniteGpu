using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal static class FilterStreamingScenarios
{
    private const long GB = 1_000_000_000;

    internal static void Verify()
    {
        const string task = "text-to-image";
        var network = new PipelineNetwork(PipelineFamily.Diffusion, 1, 1, 1, 1, 1);
        long offset = 4096;
        WeightSlice[] index =
        [
            Weight("text_encoder.text_model.embeddings.position_embedding", 77, 128),
            Weight("unet.conv_in", 50_000, 4, 3, 3),
            Weight("unet.mid_block.resnets.0.conv1", 50_000, 50_000, 3, 3),
            Weight("vae.decoder.conv_in", 32, 4, 3, 3), Weight("vae.decoder.conv_out", 3, 32, 3, 3)
        ];
        var bundle = new PipelineBundle("local/diffusion", "pinned", task, "diffusion", "test", [])
        {
            Network = network, Program = new("diffusion", [task]), Layout = network.Measure(index, 4096), Index = index
        };
        var template = new TemplateDefinition("huggingface", bundle.Repository, [], [], Pipeline: task);
        var inputs = new BoundInputs([new() { ["text"] = JsonSerializer.SerializeToElement("snow") }], 0);
        var limits = new PipelineLimits
        {
            DiffusionImageWidth = 16, DiffusionImageHeight = 16, RuntimeMiB = 64, AllocationMarginPercent = 0,
            MaxStages = 8, MaxStageRuns = 16, MatrixWorkspaceMiB = 0
        };
        var residentOnly = new PipelineDevice(Guid.NewGuid(), 30 * GB, 100 * GB, 15, 500, 4, false);
        var streamingDevice = residentOnly with { Id = Guid.NewGuid(), SupportsTensorSections = true };
        foreach (var target in Enum.GetValues<RunTarget>())
        foreach (int count in new[] { 1, 3 })
        {
            PipelineSchedule Plan(params PipelineDevice[] pcs) => PipelineSchedule.Create(
                template with { Target = target, WorkerCount = count }, inputs, bundle, limits, pcs);
            var streamed = Plan(residentOnly, streamingDevice);
            Require(streamed.ExtendedStreaming && streamed.RequiresTensorProtocol);
            Require(streamed.Preferences.All(id => id == streamingDevice.Id));
            Require(streamed.PeakBytes <= streamingDevice.MemoryBytes && streamed.Stages.Length == count);
            var denoiser = streamed.Stages.Single(s => s.First <= 1 && s.First + s.Count > 1);
            Require(denoiser.StreamFromBytes == 90 * GB && denoiser.DownloadBytes >= 45 * GB);
            var resident = Plan(residentOnly with { MemoryBytes = 120 * GB }, streamingDevice);
            Require(!resident.ExtendedStreaming && !resident.RequiresTensorProtocol);
            Require(resident.Stages.All(s => s.StreamFromBytes == 0));
            VerifyLease(resident);
            VerifyLease(streamed);
            try { Plan(residentOnly); }
            catch (AdmissionException) { continue; }
            throw new InvalidOperationException("A provider without tensor sections accepted a streamed filter.");
        }
        Console.WriteLine("PASS 90 GB diffusion filter, resident and streamed filters, direct and three-stage admission.");

        void VerifyLease(PipelineSchedule plan)
        {
            var job = new PipelineJob(bundle.Repository, bundle.Revision, task, offset, [], [], 1, PipelineBundle.Runtime)
                { ExtendedStreaming = plan.ExtendedStreaming };
            var spec = new PipelineSpec("pipeline", job, plan.Preferences) { TensorSections = plan.RequiresTensorProtocol };
            string json = JsonSerializer.Serialize(spec, JsonSerializerOptions.Web);
            Require(json.StartsWith(PipelineSpec.TensorPrefix, StringComparison.Ordinal) == plan.ExtendedStreaming);
            Require(json.Contains("extendedStreaming", StringComparison.Ordinal) == plan.ExtendedStreaming);
            var restored = JsonSerializer.Deserialize<PipelineSpec>(json, JsonSerializerOptions.Web)!;
            Require(restored.Pipeline.ExtendedStreaming == plan.ExtendedStreaming);
        }

        WeightSlice Weight(string name, params long[] axes)
        {
            long bytes = axes.Aggregate(2L, (n, d) => checked(n * d));
            var tensor = new WeightSlice(name + ".weight", "fixture", offset, bytes, "BF16", axes);
            offset += bytes;
            return tensor;
        }
    }
}
