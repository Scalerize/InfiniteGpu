using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed partial record PipelineSchedule
{
    internal GuidanceQuote? Guidance { get; init; }

    private sealed record GuidedPlacement(DeviceStage[] Stages, Dictionary<int, PipelineGuidance> Pairs,
        GuidanceQuote? Summary);

    // Utility can be assessed only on the final tile size and worker capacities.
    // The serial placement always remains a valid fallback for a preferred pair.
    private static GuidedPlacement PairGuidance(DeviceStage[] original, DevicePlanner planner,
        DiffusionLayout? layout, DiffusionWorkspace? memory, PipelineLimits policy, string? task,
        PipelineDevice[] devices, long target, GuidancePreference preference, int items)
    {
        if (preference == GuidancePreference.Serial) return new(original, [], null);
        if (!Enum.IsDefined(preference) || layout?.SupportsPairedGuidance(task) != true ||
            layout.Denoising is not { } path || memory == null || items <= 0)
            throw new AdmissionException(422, "This operation does not expose two independent guidance predictions.");

        bool required = preference == GuidancePreference.RequirePair;
        var size = RenderSize(policy, task);
        long limit = (long)policy.MaxActivationMiB << 20;
        var pairs = new Dictionary<int, PipelineGuidance>();
        long total = 0, duplicate = 0;
        for (int block = path.Denoise; block <= path.LastDenoise; ++block)
        {
            var profile = layout.PairedGuidance(size, block, policy.DiffusionSteps,
                policy.DiffusionGuidance, new PipelineRuntimeLimits().DiffusionGuidance);
            if (profile == null) continue;
            try
            {
                if (memory.TransferBytes(block - 1) > limit || memory.TransferBytes(block) > limit)
                    throw new InvalidDataException("A guidance boundary exceeds the transfer limit.");
                _ = GuidanceWire.Validate(profile, limit);
            }
            catch (Exception error) when (error is InvalidDataException or OverflowException)
            {
                return Decline("guidance_transfer_limit");
            }
            pairs.Add(block, profile with { Required = required });
            total = checked(total + profile.PayloadBytes);
        }
        if (pairs.Count == 0) return Decline("guidance_not_needed");
        var stages = new List<DeviceStage>(original.Length + 3);
        foreach (var placement in original)
        {
            var range = placement.Stage.Range;
            int first = range.Start;
            for (int block = Math.Max(first, path.Denoise); block < range.End && block <= path.LastDenoise; ++block)
            {
                if (!pairs.TryGetValue(block, out var profile)) continue;
                if (first < block) stages.Add(planner.Restrict(placement, first, block));
                var isolated = planner.Restrict(placement, block, block + 1);
                long overhead = GuidanceWire.Workspace(profile);
                long disk = checked(isolated.Stage.DownloadBytes + ScratchDisk(policy));
                var candidates = devices.Where(d => d.Id != Guid.Empty && d.SupportsGuidance &&
                        d.NetworkMbps > 0 && double.IsFinite(d.NetworkMbps) && d.MemoryBytes > overhead && d.DiskBytes >= disk)
                    .DistinctBy(d => d.Id).OrderByDescending(d => d.MemoryBytes).ToArray();
                if (candidates.Length < 2) return Decline("guidance_unavailable");

                // Both peers run the same interval. Refit only that interval
                // to the smaller PC's capacity, leaving its neighbours intact.
                long capacity = candidates[1].MemoryBytes;
                if (target > 0) capacity = Math.Min(capacity, target);
                if (planner.FitProjectionBudget(isolated, capacity - overhead) is not { } fitted)
                    return Decline("guidance_unavailable");
                var stage = fitted.Stage;
                long bytes = checked(stage.MemoryBytes + overhead);
                var eligible = candidates.Where(d => d.MemoryBytes >= bytes)
                    .OrderByDescending(d => d.Cached).ThenByDescending(d => d.NetworkMbps)
                    .ThenBy(d => d.Id).Take(2).ToArray();
                if (!required && !WorthTransfer(eligible, stage, profile)) return Decline("guidance_slow_link");
                capacity = Math.Min(capacity, eligible.Min(d => d.MemoryBytes));
                duplicate = checked(duplicate + stage.DownloadBytes);
                stages.Add(fitted with
                {
                    Stage = stage with { MemoryBytes = bytes },
                    PreferredDevice = eligible[0].Id, MemoryLimit = capacity
                });
                first = block + 1;
            }
            if (first == range.Start) stages.Add(placement);
            else if (first < range.End) stages.Add(planner.Restrict(placement, first, range.End));
        }
        int workers = checked(stages.Count + pairs.Count);
        if (workers > policy.MaxStages || (long)workers * items > policy.MaxStageRuns)
            return Decline("guidance_stage_limit");
        return new(stages.ToArray(), pairs, new(checked(pairs.Count * items),
            checked(total * items), checked(duplicate * items)));

        GuidedPlacement Decline(string reason)
        {
            if (!required) return new(original, [], new(0, 0, 0, reason));
            throw reason switch
            {
                "guidance_unavailable" => new AdmissionException(503,
                    "Paired guidance needs two available, compatible PCs with direct connections enabled."),
                "guidance_not_needed" => new AdmissionException(422,
                    "This schedule does not use a guidance scale above one."),
                "guidance_transfer_limit" => new AdmissionException(422,
                    "Paired guidance exceeds TaskLimits:Pipelines:MaxActivationMiB."),
                _ => new AdmissionException(422, "Paired guidance exceeds the stage or run limit.")
            };
        }
    }

    private static bool WorthTransfer(PipelineDevice[] devices, BlockStage stage, PipelineGuidance profile)
    {
        // For an optional pair, avoid a second copy when even the saved weight
        // read per step is shorter than a round trip on the measured link.
        double rate = devices.Min(d => d.NetworkMbps) * 125000;
        double latency = devices.Sum(d => d.LatencyMs) / 1000;
        double bandwidth = devices.Max(d => d.Bandwidth) * 1e9;
        if (!(bandwidth > 0) || !double.IsFinite(bandwidth) || !(latency >= 0)) return false;
        int steps = profile.End - profile.First;
        // A second cold download can overlap the first one, but not on a
        // PC that already has the interval in cache.
        double Cold(PipelineDevice d) => d.Cached ? 0 : stage.DownloadBytes / (d.NetworkMbps * 125000);
        double extra = Math.Max(0, Cold(devices[1]) - Cold(devices[0]));
        return extra + profile.PayloadBytes / rate + latency * (GuidanceWire.Acknowledgements(profile) + 2)
            < stage.DownloadBytes / bandwidth * steps;
    }
}
