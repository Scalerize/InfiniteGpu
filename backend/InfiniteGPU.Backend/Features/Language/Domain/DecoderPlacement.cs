using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Prefer a placement that can finish over recent direct paths or the configured
/// relay. A missing route sample never invalidates an otherwise feasible placement.</summary>
internal static class DecoderPlacement
{
    internal static PlacementAttempt Fit(HubRevision revision, Workload job, WorkerOffer[] offers, int requested,
        PlacementOptions routing, bool allowBfloat16, LanguageOptions policy, Func<string, string, bool>? direct,
        CancellationToken ct)
    {
        var shape = revision.Config.Shape;
        routing = routing with
        {
            AllowWeightPhases = policy.AllowWeightPhases,
            AllowWeightRows = revision.HasNativeRows
        };
        var initial = PipelinePlanner.Fit(shape, job, offers, requested, routing, allowBfloat16, ct);
        if (initial.Placement is not { Stages.Count: > 1 }) return initial;
        long budget = (long)Math.Min(policy.MaxRelayMiB, policy.MaxHourlyRelayMiB) << 20;
        if (Fits(initial)) return initial;
        // A smaller route search must not turn a viable set of complete archives
        // into repeated downloads on one PC. Unknown direct links can still succeed.
        routing = routing with
        {
            AllowWeightPhases = initial.Workload.PhaseWeights,
            AllowWeightRows = initial.Workload.SliceWeightRows
        };

        // A slower, already negotiated group may be preferable when the fastest group
        // would require more relay bytes than available. Keep the extra search bounded.
        if (direct != null)
        {
            var peers = DirectPeers(offers, direct);
            if (peers.Length >= Math.Max(2, requested) && peers.Length < offers.Length)
            {
                var known = PipelinePlanner.Fit(shape, job, peers, requested, routing, allowBfloat16, ct);
                if (Fits(known)) return known;
            }
        }

        // Do not change the requested cohort, precision or context to enforce an estimate.
        // Direct connections can still succeed even if no fully relayed route fits.
        if (requested > 0) return initial;
        var traffic = Traffic(initial);
        int limit = traffic.MaximumStages(budget, routing.MaximumStages);
        var fallback = PipelinePlanner.Fit(shape, job, offers, 0, routing with { MaximumStages = limit },
            allowBfloat16, ct);
        return Fits(fallback) ? fallback : initial;

        bool Fits(PlacementAttempt attempt)
        {
            if (attempt.Placement is not { Stages: var stages }) return false;
            if (stages.Count == 1) return true;
            var bytes = Traffic(attempt);
            if (bytes.MaximumStages(budget, stages.Count) == stages.Count) return true;
            if (direct == null) return false;
            Span<bool> known = stackalloc bool[stages.Count - 1];
            for (int i = 1; i < stages.Count; ++i) known[i - 1] = direct(stages[0].Worker, stages[i].Worker);
            return bytes.Fits(known, budget);
        }

        RelayTraffic Traffic(PlacementAttempt attempt) => RelayTraffic.Estimate(shape, attempt.Workload, routing,
            shape.LookupBytes == 0 && shape.Latent?.Loop == null ? [] : attempt.Placement!.Stages.Select(s => s.Layers).ToArray());
    }

    private static WorkerOffer[] DirectPeers(WorkerOffer[] offers, Func<string, string, bool> direct)
    {
        // The leader is the centre of a star. Find the largest recently observed star
        // and recheck the selected leader after the planner accounts for memory and disk.
        Span<int> degree = stackalloc int[offers.Length];
        degree.Clear();
        int centre = 0;
        for (int i = 0; i < offers.Length; ++i)
        {
            for (int j = i + 1; j < offers.Length; ++j)
            {
                if (!direct(offers[i].Id, offers[j].Id)) continue;
                ++degree[i];
                ++degree[j];
            }
            if (degree[i] > degree[centre]) centre = i;
        }
        if (degree[centre] == 0) return [];
        var leader = offers[centre];
        return Array.FindAll(offers, peer => peer == leader || direct(leader.Id, peer.Id));
    }
}
