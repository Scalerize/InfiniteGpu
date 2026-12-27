using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static async Task GuidanceSchedulesAsync()
    {
        const string task = "text-to-video";
        var structure = new DenoisingStack(2, 32, 96, 32, 4, true, "embedding", 2, 32, 96, 16)
            { TextSections = true };
        var model = new PipelineNetwork(PipelineFamily.Diffusion, structure.Blocks - 2, 32, 96, 4, 1024)
            { Denoising = structure };
        var diffusion = new DiffusionLayout(8, 4, 1, 2, 2, 16, 8, 0, 32, 4, 32, 96, 2)
        {
            Denoising = structure, Guidance = new(8, false, new(1000, 1, false, false))
        };
        Require(diffusion.SupportsPairedGuidance(task) && !diffusion.SupportsPairedGuidance("image-to-video") &&
            !diffusion.SupportsPairedGuidance("text-generation"));
        var block = new BlockFootprint(GiB / 4, GiB / 4);
        var layout = new PipelineLayout(model, Enumerable.Repeat(block, model.Blocks).ToArray(), default, 1024, diffusion);
        var bundle = new PipelineBundle("local/fixture", new string('d', 40), task, "", "", [])
            { RequiresComponentRuntime = true, Network = model, Layout = layout };
        var template = new TemplateDefinition("pipeline", bundle.Repository, [], [], bundle.Revision, task);
        var input = new BoundInputs([new() { ["prompt"] = JsonSerializer.SerializeToElement("short") }], 0);
        var limits = new PipelineLimits
        {
            AllocationMarginPercent = 0, MatrixWorkspaceMiB = 0,
            DiffusionSteps = 2, DiffusionTextLength = 8, DiffusionVideoWidth = 128,
            DiffusionVideoHeight = 128, DiffusionVideoFrames = 17, DiffusionGuidance = 5
        };
        var a = new PipelineDevice(Guid.NewGuid(), 8 * GiB, 32 * GiB, 8, 1000, .1, true)
            { SupportsGuidance = true, SupportsTensorSections = true };
        var b = a with { Id = Guid.NewGuid() };
        const GuidancePreference optional = GuidancePreference.PreferPair;
        const GuidancePreference required = GuidancePreference.RequirePair;
        PipelineSchedule Plan(GuidancePreference preference, PipelineDevice[] pcs, PipelineLimits? policy = null) =>
            PipelineSchedule.Create(template with
            {
                Partitioning = new() { Enabled = true, Guidance = preference }
            }, input, bundle, policy ?? limits, pcs);

        var serial = Plan(GuidancePreference.Serial, [a, b]);
        Require(serial.Guidance == null && serial.Stages.All(s => s.Guidance == null));
        var strict = Plan(required, [a, b]);
        var profile = PairProfile with { Block = structure.Denoise, Required = true };
        var active = strict.Stages.Single(s => s.Guidance != null);
        Require(active.Guidance == profile && active.Count == 1 && strict.Stages.Length >= 3 &&
            strict.Guidance == new GuidanceQuote(1, profile.PayloadBytes, active.DownloadBytes));
        // Exercise the HTTP field names that the request form reads. A legacy
        // serial quote must remain byte compatible and omit this optional part.
        var quote = new QuoteDto(null, null, "test", "cpu", "items", 1, 0, "0", "USD", false);
        JsonElement Describe(PipelineSchedule plan) =>
            JsonSerializer.SerializeToElement(quote with { Guidance = plan.Guidance }, JsonSerializerOptions.Web);
        Require(!Describe(serial).TryGetProperty("guidance", out _));
        var payload = Describe(strict).GetProperty("guidance");
        Require(payload.GetProperty("pairedStages").GetInt32() == 1 &&
            payload.GetProperty("payloadBytes").GetInt64() == profile.PayloadBytes &&
            payload.GetProperty("duplicatedWeightBytes").GetInt64() == active.DownloadBytes);
        // One PC has room for the complete matrix. The other needs row reads,
        // with exactly the same weights and no change to the quote's byte totals.
        const long matrix = 128L << 20;
        var tiled = bundle with
        {
            Layout = layout with { Projections = [new(structure.Denoise, matrix, 4096, Extended: true)] }
        };
        long needed = active.MemoryBytes - matrix + PipelinePlanner.ConversionBufferBytes;
        PipelineSchedule Heterogeneous(long available) => PipelineSchedule.Create(template with
        {
            Partitioning = new() { Enabled = true, Guidance = required }
        }, input, tiled, limits, [a, b with { MemoryBytes = available }]);
        var small = Heterogeneous(needed);
        var streamed = small.Stages.Single(s => s.Guidance != null);
        Require(small.ExtendedStreaming && streamed.StreamFromBytes == matrix &&
            streamed.MemoryBytes == needed && streamed.MemoryBytes < active.MemoryBytes &&
            streamed.DownloadBytes == active.DownloadBytes && streamed.Guidance == active.Guidance &&
            small.Guidance == strict.Guidance && small.PeakBytes <= strict.PeakBytes);
        Refuse(() => Heterogeneous(needed - 1));
        Console.WriteLine($"PASS guidance on unequal PCs, {active.MemoryBytes} to {needed} reserved bytes, identical transfer.");

        var several = PipelineSchedule.Create(template with
        {
            MaxItems = 2,
            Partitioning = new() { Enabled = true, Guidance = required }
        }, new BoundInputs([input.Items[0], new(input.Items[0])], 0), bundle, limits, [a, b]);
        Require(several.Guidance == new GuidanceQuote(2, 2 * profile.PayloadBytes, 2 * active.DownloadBytes));
        var preferred = Plan(optional, [a, b]);
        Require(preferred.Guidance == strict.Guidance && preferred.Stages.Single(s => s.Guidance != null)
            .Guidance is { Required: false });
        var fallback = Describe(Plan(optional, [a, a])).GetProperty("guidance");
        Require(fallback.GetProperty("diagnostic").GetString() == "guidance_unavailable" &&
            fallback.GetProperty("pairedStages").GetInt32() == 0 &&
            fallback.GetProperty("payloadBytes").GetInt64() == 0 &&
            fallback.GetProperty("duplicatedWeightBytes").GetInt64() == 0);
        Require(Plan(optional, [a, b with { SupportsGuidance = false }]).Guidance?.Diagnostic == "guidance_unavailable");
        Require(Plan(optional, [a, b with { NetworkMbps = .5 }]).Guidance?.Diagnostic == "guidance_slow_link");
        Require(Plan(optional, [a, b], limits with { DiffusionGuidance = 1 }).Guidance?.Diagnostic ==
            "guidance_not_needed");
        Require(Plan(optional, [a, b], limits with { MaxStageRuns = 3 }).Guidance?.Diagnostic ==
            "guidance_stage_limit");
        Require(Plan(optional, [a, b with { Cached = false }]).Guidance?.Diagnostic == "guidance_slow_link");
        var limited = limits with { MaxActivationMiB = 1, DiffusionSteps = 20 };
        Require(Plan(optional, [a, b], limited).Guidance?.Diagnostic == "guidance_transfer_limit");
        Refuse(() => Plan((GuidancePreference)42, [a, b]));
        Refuse(() => Plan(required, [a]));
        Refuse(() => Plan(required, [a, b with { SupportsGuidance = false }]));
        Refuse(() => Plan(required, [a, b], limited));
        var large = a with { Id = Guid.NewGuid(), MemoryBytes = 12 * GiB, SupportsGuidance = false };
        var blocked = a with { Id = Guid.NewGuid(), MemoryBytes = 14 * GiB };
        var fleet = new PipelineCapacity([new(large, 0m), new(blocked, 3m), new(a, 1m), new(b, 1m)], 2);
        var page = fleet.Devices(1m);
        Require(page.Length == 2 && page[0] == large);
        var direct = fleet.GuidanceWindow(page, 1m, 4 * GiB);
        Require(direct.Length == 2 && direct.All(d => (d.Id == a.Id || d.Id == b.Id) && d.MemoryBytes == 4 * GiB));
        var selected = await fleet.PlanAsync(new(1m, 1m), (pcs, _, _) =>
            Task.FromResult(Plan(required, pcs)), required);
        Require(selected.Guidance == strict.Guidance && fleet.Devices(1m).SequenceEqual(page));
        var single = new PipelineCapacity([new(a, 1m), new(b, 1m)], 1);
        Require(single.GuidanceWindow(single.Devices(1m), 1m, 0).Length == 1);
        Console.WriteLine("PASS guidance quote, distinct PCs, protocol, payload and duplicate weight cost, fallback policies.");

        static void Refuse(Action plan)
        {
            try { plan(); }
            catch (AdmissionException) { return; }
            throw new InvalidDataException("A strict pair was accepted without sufficient devices or transfer budget.");
        }
    }
}
