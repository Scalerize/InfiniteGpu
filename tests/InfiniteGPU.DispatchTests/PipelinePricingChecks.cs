using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal static class PipelinePricingChecks
{
    private const long GiB = 1L << 30;
    private static FrozenPrice Price(long peak) => new RateCard().Compute(1, peak, 0, false, false);
    internal static readonly PipelineRates Rates = new(Price(8 * GiB).ConservativeHourly, Price(8 * GiB + 1).ConservativeHourly);

    internal static async Task VerifyAsync(PipelineCapacity network, Guid id)
    {
        const string task = "feature-extraction";
        var model = new PipelineNetwork(PipelineFamily.Encoder, 6, 512, 2048, 8, 4096)
            { TextEncoder = new TextEncoderGeometry(0, false, TextPositionBias.None) };
        var block = new BlockFootprint(10 * GiB / model.Blocks, 10 * GiB / model.Blocks);
        var layout = new PipelineLayout(model, Enumerable.Repeat(block, model.Blocks).ToArray(), default, 1024);
        var bundle = new PipelineBundle("local/fixture", new string('d', 40), task, "", "", [])
            { Network = model, Layout = layout };
        var definition = new TemplateDefinition("huggingface", bundle.Repository, [], [], bundle.Revision, task);
        var input = new BoundInputs([new() { ["text"] = JsonSerializer.SerializeToElement("short") }], 0);
        var policy = new PipelineLimits { AllocationMarginPercent = 0, MatrixWorkspaceMiB = 0 };
        Task<PipelineSchedule> Plan(PipelineDevice[] devices, decimal hourly, long ceiling) =>
            Task.FromResult(PipelineSchedule.Create(definition, input, bundle, policy, devices));

        var main = network.Devices(Rates.Standard).Single(d => d.Id == id);
        Require(network.Devices(Rates.HighMemory).Length == 0);
        var resident = await Plan([main], Rates.Standard, 0);
        Require(resident.Stages.Length == 1 && Price(resident.PeakBytes).Profile == "memory");
        var cut = await network.PlanAsync(Rates, Plan);
        Require(cut.Stages.Length > 1 && Price(cut.PeakBytes).Profile == "cpu" && cut.Preferences.All(p => p == id));
        var accepted = await network.PlanAsync(new(Rates.Standard, Rates.Standard, StandardOnly: true), Plan);
        Require(accepted.Stages.SequenceEqual(cut.Stages));

        // A cheaper or tensor-capable PC behind the initial offer window must
        // stay available without displacing legacy workers for normal plans.
        var other = main with { Id = Guid.NewGuid(), MemoryBytes = 12 * GiB, SupportsTensorSections = true };
        var larger = main with { MemoryBytes = 16 * GiB, SupportsTensorSections = false };
        var fleet = new PipelineCapacity([new(larger, .058m), new(other, .01m)], 1);
        var affordable = await fleet.PlanAsync(Rates, Plan);
        Require(affordable.Preferences is [var chosen] && chosen == other.Id && Price(affordable.PeakBytes).Profile == "memory");
        var ordinary = await fleet.PlanAsync(new(Rates.Standard, Rates.Standard), Plan);
        Require(ordinary.Preferences is [var normal] && normal == larger.Id);
        var compatible = await fleet.PlanAsync(new(Rates.Standard, Rates.Standard), (devices, hourly, ceiling) =>
            devices[0].SupportsTensorSections ? Plan(devices, hourly, ceiling) : throw new AdmissionException(503, "Legacy"));
        Require(compatible.Preferences is [var tensor] && tensor == other.Id);
        Console.WriteLine("PASS pipeline pricing: memory placement, CPU cut and quote replay, bounded protocol fallback.");
    }
}
