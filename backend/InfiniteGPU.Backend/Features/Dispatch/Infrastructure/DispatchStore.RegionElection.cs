using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Delegation.Domain;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record RegionClaim(Guid Id, string Owner, RunTarget Target, string Pricing, decimal Reserved,
        Guid? Preferred, Guid? Excluded, bool Portable, bool Training, int Sequence, byte[] Version);

    // Fetch fixed-size scheduling facts only for provisional matches on this dispatch page.
    // The session head must still own the uncharged attempt. A retry gets the original
    // family breakdown and immutable rates but cannot immediately reclaim its failed PC.
    private static readonly Func<AppDbContext, Guid[], DateTime, DateTime, IAsyncEnumerable<RegionClaim>> Claims =
        EF.CompileAsyncQuery((AppDbContext context, Guid[] ids, DateTime now, DateTime retryBefore) =>
            from s in context.Subtasks.AsNoTracking().TagWith("Dispatch.RegionClaims")
            join q in context.RegionSessions on s.TaskId equals q.LastTaskId
            where ids.Contains(s.Id) && q.UserId == s.Task.UserId && q.ExpiresAtUtc > now && q.ClosedAtUtc == null &&
                q.ExpiresAtUtc == s.Task.RegionExpiresAtUtc && s.Task.Type == TaskType.Inference &&
                s.Task.PricingJson != null && s.Task.ChargedUsd == null && !s.Cooperative && !s.Pipeline &&
                (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Failed && s.RequiresReassignment) &&
                !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) &&
                q.Target == (s.Task.Personal ? RunTarget.Personal : s.Task.Mixed ? RunTarget.Mixed : RunTarget.Network)
            select new RegionClaim(s.Id, q.UserId, q.Target, s.Task.PricingJson!, s.Task.EstimatedCost,
                s.PreferredDeviceId, s.ReassignmentRequestedAtUtc <= retryBefore ? null : s.PreviousDeviceId,
                s.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker),
                s.ExecutionSpecJson.Contains(WorkerEngines.PhaseMarker), q.Sequence, s.RowVersion));

    private sealed record RegionChoice(RegionClaim Claim, RegionDemand Demand, RegionPlacement.Election Election);

    private async Task ElectRegionsAsync(List<Candidate> pairs, Dictionary<Guid, RegionChoice> choices,
        DateTime retryBefore, CancellationToken ct)
    {
        if (!pairs.Any(p => p.NeedsRegionElection)) return;
        var pending = pairs.Where(p => p.NeedsRegionElection).DistinctBy(p => p.Id)
            .Take(_limits.CandidateWindow).ToDictionary(p => p.Id);
        var now = Now;
        var phones = PhoneSharingEnabled;
        var since = now.AddMinutes(-_limits.MaxProfileAgeMinutes);
        var elections = new Dictionary<Guid, RegionChoice>();
        await foreach (var claim in Claims(db, pending.Keys.ToArray(), now, retryBefore).WithCancellation(ct))
        {
            var pair = pending[claim.Id];
            var price = FrozenPrice.Restore(claim.Pricing);
            if (price.Maximum != claim.Reserved || price.Unit != "item" ||
                RegionDemand.Read(claim.Pricing) is not { } demand ||
                price.RegionPhase != (claim.Training ? demand.Work.Phase : null) ||
                !RegionWorkload.AllowsPhase(claim.Training, demand.Work.Phase, claim.Sequence)) continue;
            var run = new RunContext { Target = claim.Target };
            var election = new RegionPlacement.Election(run, claim.Owner, pair.Ram, pair.Disk,
                pair.RequiredMbps, pair.RequiredTops, pair.Safety, demand, price.Rates, claim.Reserved, phones);
            elections.Add(claim.Id, new(claim, demand, election));
        }
        if (elections.Count == 0) return;

        // A direct accept must compete against the entire live fleet, including faster devices
        // outside this page. Scan each page just once, independently of the number of tasks.
        var request = new WorkerOffers.Request(WorkerOffers.Engine.Region, "", RunTarget.Mixed, null, "");
        await foreach (var offer in WorkerOffers.ReadAsync(db, since, [], request, ct))
        {
            if (offer.Busy) continue;
            foreach (var route in elections.Values)
                if (offer.Id != route.Claim.Excluded) route.Election.Consider(offer);
        }

        for (int i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            if (!pair.NeedsRegionElection || !elections.TryGetValue(pair.Id, out var route) ||
                route.Election.Best is not { } best || best.Device != pair.DeviceId ||
                route.Election.Winner is not { } winner || winner.ConnectionId != pair.ConnectionId ||
                winner.Owner != pair.ProviderId || winner.MeasuredAt != pair.MeasuredAt) continue;
            pairs[i] = pair with
            {
                NeedsRegionElection = false, CachePreference = 2,
                Tops = route.Election.AvailableTops,
                Video = best.Gpu ? route.Demand.Ram : 0,
                AutomaticOnnx = best.PortableProfile != null && route.Demand.Profile?.CpuOnly != true
            };
            choices[pair.Id] = route;
        }
    }

    private sealed record RouteSpec(Guid Id, string Json);
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<RouteSpec>> RouteSpecs =
        EF.CompileAsyncQuery((AppDbContext context, Guid[] ids) =>
            context.Subtasks.AsNoTracking().TagWith("Dispatch.RegionRouteSpecs").Where(s => ids.Contains(s.Id))
                .Select(s => new RouteSpec(s.Id, s.ExecutionSpecJson)));

    // Only definitive winners may lower a hold or change execution requirements. Claims on
    // other devices, rejected offers and rolled-back batches cannot alter price or sources.
    private async Task BindRegionChoicesAsync(List<Candidate> selected, Dictionary<Guid, RegionChoice> choices,
        CancellationToken ct)
    {
        var changed = selected.Where(p => choices.TryGetValue(p.Id, out var c) &&
            (c.Claim.Preferred != p.DeviceId || c.Claim.Portable != (c.Election.Best!.PortableProfile != null) ||
             FrozenPrice.Restore(c.Claim.Pricing).Profile != c.Election.Best!.Price.Profile)).ToArray();
        if (changed.Length == 0) return;
        var specs = await RouteSpecs(db, changed.Select(p => p.Id).ToArray()).ToDictionaryAsync(s => s.Id, cancellationToken: ct);
        foreach (var pair in changed)
        {
            var choice = choices[pair.Id];
            var best = choice.Election.Best!;
            var price = best.Price;
            var pricing = choice.Demand.Freeze(price);
            var spec = JsonNode.Parse(specs[pair.Id].Json)!.AsObject();
            spec.Remove("kernelProfile");
            spec.Remove("portableProfile");
            if (best.PortableProfile != null) spec["portableProfile"] = best.PortableProfile;
            else spec["kernelProfile"] = JsonSerializer.SerializeToNode(best.Profile, Json);
            var json = spec.ToJsonString();
            Expect(await db.Tasks.Where(t => t.Id == pair.TaskId && t.ChargedUsd == null &&
                    t.EstimatedCost >= price.Maximum && t.PricingJson == choice.Claim.Pricing)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(t => t.RequiresGpu, best.Gpu).SetProperty(t => t.RequiresNpu, best.Npu)
                    .SetProperty(t => t.RequiredVideoMemoryBytes, pair.Video)
                    .SetProperty(t => t.PricingJson, pricing).SetProperty(t => t.EstimatedCost, price.Maximum)
                    .SetProperty(t => t.ReferenceHourly, price.ConservativeHourly), ct));
            Expect(await db.Subtasks.Where(s => s.Id == pair.Id && s.RowVersion == choice.Claim.Version)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.RequiresGpu, best.Gpu).SetProperty(s => s.RequiresNpu, best.Npu)
                    .SetProperty(s => s.RequiredVideoMemoryBytes, pair.Video)
                    .SetProperty(s => s.PreferredDeviceId, pair.DeviceId)
                    .SetProperty(s => s.ExecutionSpecJson, json), ct));
        }
    }
}
