using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Stage counts in a pipeline are preferences. A memory ceiling is a hard limit,
/// including when a waiting group is fitted again on a different set of workers.</summary>
internal sealed record DecoderPreference(int Stages, long MemoryBytes);

/// <summary>Prefer a placement that can finish over recent direct paths or the configured
/// relay. A missing route sample never invalidates an otherwise feasible placement.</summary>
internal static class DecoderPlacement
{
    // The complete reader ships with every current worker. Only the capabilities
    // of the selected engine can restrict tensor partitioning or LoRA training.
    internal static int Online(TransformerShape shape, Workload job, WorkerOffer[] offers, bool tensor) =>
        tensor || shape.RequiresTensorProtocol ? offers.Count(o => o.SupportsTensorWork(job)) : offers.Length;

    internal static PlacementAttempt Fit(HubRevision revision, Workload job, WorkerOffer[] offers, int requested,
        PlacementOptions routing, bool allowBfloat16, LanguageOptions policy, Func<string, string, bool>? direct,
        CancellationToken ct, DecoderPreference? preference = null)
    {
        var first = Search(revision, job, offers, requested, routing, allowBfloat16, policy, direct, ct, preference);
        if (first.Placement is not { Stages: var stages } || first.Workload.StreamWeights ||
            !offers.Any(o => o.ProjectionTimings != null && o.CanProject(first.Workload.RuntimeBytes) &&
                stages.Any(s => s.Worker == o.Id && !o.CanProject(s.PeakBytes)))) return first;

        // Only the chosen partition has a concrete peak. Repeat the bounded search once,
        // keeping CPU timings, memory, prices and permissions intact. An unchanged single
        // stage has the same footprint on every host. For a repartitioned group only
        // retain acceleration guaranteed to fit even its largest possible stage.
        ct.ThrowIfCancellationRequested();
        bool fixedPeak = requested == 1 && stages.Count == 1 && first.Workload == job && !job.CheckpointActivations;
        var safe = Array.ConvertAll(offers, o => o.ProjectionTimings == null ||
            o.CanProject(fixedPeak ? stages[0].PeakBytes : o.MemoryBytes)
                ? o : o with { ProjectionStageLimit = 0 });
        return Search(revision, job, safe, requested, routing, allowBfloat16, policy, direct, ct, preference);
    }

    private static PlacementAttempt Search(HubRevision revision, Workload job, WorkerOffer[] offers, int requested,
        PlacementOptions routing, bool allowBfloat16, LanguageOptions policy, Func<string, string, bool>? direct,
        CancellationToken ct, DecoderPreference? preference = null)
    {
        var shape = revision.Config.Shape;
        if (requested > shape.Layers || shape.RequiresTensorProtocol)
            offers = Array.FindAll(offers, o => o.SupportsTensorWork(job));
        if (preference != null)
        {
            if (preference.MemoryBytes > 0)
                offers = Array.ConvertAll(offers, o => o with
                {
                    MemoryBytes = Math.Min(o.MemoryBytes, preference.MemoryBytes),
                    ProjectionStageLimit = o.CanProject(1) ? Math.Min(o.ProjectionStageLimit, preference.MemoryBytes) : 0
                });
            if (preference.Stages > 0)
            {
                int ranks = preference.Stages > shape.Layers && revision.HasTensorRanges
                    ? Math.Max(shape.Layers, TensorSlice.MaximumRanks(shape)) : shape.Layers;
                int count = Math.Min(Math.Min(preference.Stages, offers.Length), Math.Min(routing.MaximumStages, ranks));
                if (count > 0)
                {
                    var preferred = Search(revision, job, offers, count, routing, allowBfloat16, policy, direct, ct);
                    if (preferred.Placement != null) return preferred;
                }
            }
        }
        // A stored request may have outlived its original workers or the old
        // frame limit. Losing eligibility must not abort the dispatch cycle.
        if (offers.Length == 0 || requested > offers.Length || requested > routing.MaximumStages ||
            policy.OfferLimit > 0 && requested > policy.OfferLimit) return new(job, null);
        if (policy.OfferLimit > 0 && offers.Length > policy.OfferLimit)
        {
            var standard = Search(revision, job, offers[..policy.OfferLimit], requested, routing,
                allowBfloat16, policy, direct, ct);
            if (!revision.HasTensorRanges || requested == 1 ||
                standard.Placement != null && !standard.Workload.StreamWeights && standard.Workload.AttentionPageTokens == 0)
                return standard;
            var current = offers.Where(o => o.SupportsTensorWork(job)).Take(policy.OfferLimit).ToArray();
            if (current.Length < Math.Max(2, requested)) return standard;
            var other = Search(revision, job, current, requested, routing, allowBfloat16, policy, direct, ct);
            return other.Placement != null && (standard.Placement == null ||
                PipelinePlanner.PreferTensorPlan(shape, standard, other, offers, routing)) ? other : standard;
        }
        routing = routing with
        {
            AllowWeightPhases = policy.AllowWeightPhases,
            AllowWeightRows = revision.HasNativeRows,
            AllowTensorSlices = revision.HasTensorRanges && DecoderPayload.TensorRowBytes(shape,
                job.LeaderMediaFileBytes > 0, job.ContextTokens) <= policy.FrameBytes - DecoderPayload.FrameOverhead
        };
        if (requested > shape.Layers && !routing.AllowTensorSlices) return new(job, null);
        var initial = PipelinePlanner.Fit(shape, job, offers, requested, routing, allowBfloat16, ct);
        if (initial.Placement is not { Stages.Count: > 1 }) return initial;
        long budget = (long)Math.Min(policy.MaxRelayMiB, policy.MaxHourlyRelayMiB) << 20;
        var excluded = offers.Where(o => o.DirectLanguage == false).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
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
            var peers = DirectPeers(offers, Connected);
            if (peers.Length >= Math.Max(2, requested) && peers.Length < offers.Length)
            {
                var known = PipelinePlanner.Fit(shape, job, peers, requested, routing, allowBfloat16, ct);
                if (Fits(known)) return known;
            }
        }

        // A newly connected fleet may have no route history. When a large reduction is
        // unlikely to fit the relay, prefer a group that can at least attempt all its links.
        // The estimate cannot authorize peer traffic or override either provider's choice.
        if (initial.Placement.Stages[0].Layers.Slice != null)
        {
            var peers = Array.FindAll(offers, o => o.DirectLanguage == true && o.SupportsTensorWork(job));
            if (peers.Length >= Math.Max(2, requested))
            {
                if (peers.Length == offers.Length) return initial;
                var possible = PipelinePlanner.Fit(shape, job, peers, requested, routing, allowBfloat16, ct);
                if (possible.Placement != null) return possible;
            }
        }

        // Do not change the requested cohort, precision or context to enforce an estimate.
        // Direct connections can still succeed even if no fully relayed route fits.
        if (requested > 0) return CanAttemptInitial();
        var traffic = Traffic(initial);
        int limit = traffic.MaximumStages(budget, routing.MaximumStages);
        var fallback = PipelinePlanner.Fit(shape, job, offers, 0, routing with { MaximumStages = limit },
            allowBfloat16, ct);
        return Fits(fallback) ? fallback : CanAttemptInitial();

        PlacementAttempt CanAttemptInitial()
        {
            // Missing route history does not rule out a fresh direct connection.
            // A provider's explicit opt-out is different. If even the first update
            // cannot use the authorized relay, keep the job waiting for a viable PC.
            var stages = initial.Placement.Stages;
            if (excluded.Count == 0 || stages[0].Layers.Slice == null) return initial;
            Span<bool> possible = stackalloc bool[stages.Count - 1];
            bool leader = !excluded.Contains(stages[0].Worker);
            for (int i = 1; i < stages.Count; ++i)
                possible[i - 1] = leader && !excluded.Contains(stages[i].Worker);
            if (!possible.Contains(false)) return initial;
            if (budget <= 0 || job.Training && !RelayTraffic.FirstTensorUpdate(initial.Workload, shape,
                    stages.Select(s => s.Layers).ToArray()).Fits(possible, budget))
                return new(job, null);
            return initial;
        }

        bool Fits(PlacementAttempt attempt)
        {
            if (attempt.Placement is not { Stages: var stages }) return false;
            if (stages.Count == 1) return true;
            var bytes = Traffic(attempt);
            if (bytes.MaximumStages(budget, stages.Count) == stages.Count) return true;
            if (direct == null) return false;
            Span<bool> known = stackalloc bool[stages.Count - 1];
            for (int i = 1; i < stages.Count; ++i) known[i - 1] = Connected(stages[0].Worker, stages[i].Worker);
            return bytes.Fits(known, budget);
        }

        bool Connected(string a, string b) =>
            !excluded.Contains(a) && !excluded.Contains(b) && direct?.Invoke(a, b) == true;

        RelayTraffic Traffic(PlacementAttempt attempt) => RelayTraffic.Estimate(shape, attempt.Workload, routing,
            shape.LookupBytes == 0 && shape.Latent?.Loop == null && attempt.Placement!.Stages[0].Layers.Slice == null
                ? [] : attempt.Placement!.Stages.Select(s => s.Layers).ToArray());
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
