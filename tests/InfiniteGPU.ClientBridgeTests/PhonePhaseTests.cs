using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;

internal static partial class PhoneProviderTests
{
    private static async Task CheckPhasesAsync(Uri origin)
    {
        var resources = Resources.Offer(Preferences);
        var offer = resources with { LogicalRegionPhases = true };
        Check(offer.Engines is { OnnxTraining: false, PortableRegions: true } &&
            RegionWorker.NeedsRegistration(resources, offer) &&
            !RegionWorker.Intersect(resources, offer).LogicalRegionPhases &&
            !RegionWorker.Intersect(offer, resources).LogicalRegionPhases);
        foreach (var refused in new[] { RegionPhase.Forward, RegionPhase.Backward })
        {
            await using var missing = new PhaseFailure(refused);
            Check(await PortableExecution.ProbeAsync(missing, default));
            Check(!await PortableExecution.ProbePhasesAsync(missing, default));
            Check(missing.Phases == (refused == RegionPhase.Forward ? 1 : 2));
            Check(await PortableExecution.ProbeAsync(missing, default));
        }

        await using var channel = new TestKernelHost.TestChannel();
        await Reject<OperationCanceledException>(() => PortableExecution.ProbePhasesAsync(channel, new(true)));
        Check(await PortableExecution.ProbePhasesAsync(channel, default));
        foreach (var phase in new[] { RegionPhase.Forward, RegionPhase.Backward })
        foreach (bool managed in new[] { false, true })
        {
            var fixture = new PhoneTestState(typed: managed, phase: phase);
            using var http = new HttpClient(new TestStore(fixture)) { BaseAddress = origin };
            var lease = Lease(fixture);
            var grant = lease.Subtask.ExecutionSpec;
            RegionLease Spec(RegionGrant value) =>
                lease with { Subtask = lease.Subtask with { ExecutionSpec = value } };
            var executor = new PortableExecution(new MobileArtifacts(http, "test-token", fixture.Storage), channel);
            Task<SubmitResultDto> Execute(RegionLease input, HardwareCapabilitiesDto profile,
                CancellationToken ct = default) => executor.ExecuteAsync(input, "owner", profile, ct);

            await Reject<InvalidDataException>(() => Execute(lease, resources));
            await Reject<InvalidDataException>(() => Execute(lease, offer with
                { Engines = offer.Engines! with { OnnxTraining = true } }));
            foreach (var bad in new[]
            {
                grant with { RegionPhase = "optimizer" }, grant with { RegionPhase = "Backward" },
                grant with { RunMode = "training" }, grant with { TrainingRound = JsonSerializer.SerializeToElement(1) },
                grant with { TrainConfig = JsonSerializer.SerializeToElement(1) },
                grant with { PortableProfile = null }
            }) await Reject<InvalidDataException>(() => Execute(Spec(bad), offer));
            // Exercise the real server names against the trimmed phone reader. Neither an
            // optimizer instruction nor a simultaneous desktop profile belongs to this lease.
            foreach (string field in new[] { "kernelProfile", "capturedSgd", "sgdBatch" })
            {
                var wire = JsonSerializer.SerializeToNode(fixture.Request, JsonSerializerOptions.Web)!;
                wire["subtask"]!["executionSpec"]![field] = new System.Text.Json.Nodes.JsonObject();
                var crossedGrant = wire.Deserialize(ProviderJson.Default.RegionLease)!;
                await Reject<InvalidDataException>(() => Execute(crossedGrant, offer));
            }
            await Reject<OperationCanceledException>(() => Execute(lease, offer, new(true)));
            Check(fixture is { Downloads: 0, Uploads: 0 });

            string crossed = phase == RegionPhase.Forward ? "backward" : "forward";
            foreach (string? wrong in new[] { crossed, null })
                await Reject<InvalidDataException>(() => Execute(Spec(grant with { RegionPhase = wrong }), offer));
            Check(fixture is { Downloads: 2, Uploads: 0 });
            var result = await Execute(lease, offer);
            Check(fixture is { Downloads: 5, Uploads: 1 } && fixture.Uploaded!.SequenceEqual(fixture.Expected));
            Check(result.Metrics is { Device: "cpu", AcceleratorBytes: 0 } metrics &&
                metrics.RegionPhase == grant.RegionPhase);
        }
        Console.WriteLine("PASS forward/backward isolated-channel qualification, inference fallback, rejection of crossed phases, desktop profiles, SGD, canceled grants and full training.");
    }

    private sealed class PhaseFailure(RegionPhase failed) : IKernelChannel
    {
        private readonly TestKernelHost.TestChannel _kernel = new();
        internal int Phases;
        public CancellationToken Disconnected => CancellationToken.None;
        public ValueTask DisposeAsync() => _kernel.DisposeAsync();

        public Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
        {
            if (call.Region.Phase != RegionPhase.Inference) Phases++;
            if (call.Region.Phase == failed) throw new InvalidDataException("Unavailable phase.");
            return _kernel.ExecuteAsync(call, acceleration, ct);
        }
    }
}
