using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Runtime;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>Compare eligible workers for one physical inference graph. Work estimates
/// never grant an accelerator or set a price. A positive processor minimum can narrow
/// an existing automatic allowance to one measured device.</summary>
internal static class GraphRanking
{
    internal const string WorkPrefix = KernelProfileDto.Marker + "\"work\":";
    private sealed record Estimate(Guid Id, string Slice);

    // Typed profiles serialize work first. Read a fixed-size slice once per distinct task
    // fragment, never the full spec per candidate (plans can have thousands of input names).
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<Estimate>> Estimates =
        EF.CompileAsyncQuery((AppDbContext context, Guid[] ids) =>
            context.Subtasks.AsNoTracking().TagWith("Dispatch.GraphWork")
                .Where(s => ids.Contains(s.Id) && s.ExecutionSpecJson.Contains(WorkPrefix))
                .Select(s => new Estimate(s.Id, s.ExecutionSpecJson.Substring(
                    s.ExecutionSpecJson.IndexOf(WorkPrefix) + WorkPrefix.Length, 384))));

    private static GraphWorkloadDto? Read(string slice)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(slice));
            return JsonSerializer.Deserialize<GraphWorkloadDto>(ref reader, JsonSerializerOptions.Web)
                is { Valid: true } work ? work : null;
        }
        catch (JsonException) { return null; }
    }

    internal static async Task ApplyAsync(AppDbContext db, List<Candidate> pairs, bool singleWorker,
        DateTime since, DateTime retryBefore, CancellationToken ct)
    {
        if (pairs.Count == 0) return;
        var ids = pairs.Where(p => p.HasGraphWork).Select(p => p.Id).Distinct();
        var costs = new Dictionary<Guid, GraphWorkloadDto>();
        foreach (var page in ids.Chunk(WorkerOffers.PageSize))
            await foreach (var item in Estimates(db, page).WithCancellation(ct))
                if (Read(item.Slice) is { } cost) costs[item.Id] = cost;

        int count = 0;
        for (int i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            if (pair.NeedsRegionElection)
                pairs[count++] = pair;
            else if (Qualify(pair, costs.GetValueOrDefault(pair.Id), since) is { } eligible)
                pairs[count++] = eligible;
        }
        pairs.RemoveRange(count, pairs.Count - count);

        // Named accepts and claim-next are scoped to one worker. Apply the same SQL eligibility,
        // queue and private-account rules to peers before letting it skip a faster PC.
        if (!singleWorker || costs.Count == 0 || MatchPlanner.Select(pairs, 1) is not [var direct] ||
            !costs.TryGetValue(direct.Id, out var demand)) return;
        var peers = LiveWorkers.Identifiers().Where(id => id != direct.DeviceId);
        foreach (var page in peers.Chunk(WorkerOffers.PageSize))
        {
            var offers = DispatchQueries.Candidates(db, page, direct.Id, "", retryBefore,
                1, page.Length, 0, null, false, null);
            await foreach (var other in offers.WithCancellation(ct))
            {
                if (!other.HasGraphWork || Qualify(other, demand, since) is not { } alternate ||
                    alternate.GraphRank.CompareTo(direct.GraphRank) <= 0) continue;
                pairs.Clear();
                return;
            }
        }
    }

    internal static double Score(Candidate pair, GraphWorkloadDto work) =>
        Qualify(pair, work, DateTime.MinValue)?.GraphRate ?? 0;

    private static Candidate? Qualify(Candidate pair, GraphWorkloadDto? work, DateTime since)
    {
        if (pair.MeasuredAt < since)
            return pair.RequiredTops > 0 ? null : pair with { AutomaticOnnx = false, Tops = 0 };

        var hardware = LiveWorkers.CapabilitiesFor(pair.DeviceId, pair.ProviderId, pair.ConnectionId);
        var rates = ComputeRates.Remaining(hardware, pair.UsedTops, pair.Primary, pair.Tops);
        var rate = rates.For(pair.RequiredChip);
        var enough = rate >= pair.RequiredTops;
        pair = pair with { Tops = rate };
        // Compilation, complete training steps, native tasks and CPU-only profiles never
        // use an ONNX accelerator measurement as evidence for their required throughput.
        if (work == null || !pair.HasGraphWork || hardware is not
            { DeviceKind: ClientDeviceKind.Desktop, CpuEstimatedTops: > 0,
              Engines: { OnnxInference: true, OnnxTimings: { Valid: true } samples } })
            return enough ? pair : null;

        var room = pair.AvailableRam - pair.HostReservation;
        var allowed = AutomaticOnnx.Available(pair, hardware, room, pair.AvailableVideo);
        var cpu = enough ? Time(samples.Cpu, hardware.CpuEstimatedTops.Value, work.Steps * .00002, false)
            : double.PositiveInfinity;
        var gpu = allowed.Gpu ? Time(samples.Gpu, hardware.GpuEstimatedTops!.Value,
            .005 + work.Steps * .0002, true) : double.PositiveInfinity;
        var npu = allowed.Npu ? Time(samples.Npu, hardware.NpuEstimatedTops!.Value,
            .025 + work.Steps * .00035, true) : double.PositiveInfinity;
        double seconds = Math.Min(cpu, Math.Min(gpu, npu));
        if (!double.IsFinite(seconds)) return enough ? pair : null;
        if (!enough)
        {
            // Reserve the driver and the chosen arena before MatchPlanner spends the
            // remaining memory on this batch. The worker must fail closed on withdrawal.
            bool pinGpu = gpu <= npu;
            pair = pair with
            {
                PinnedChip = pinGpu ? "gpu" : "npu", Video = pinGpu ? pair.Ram : 0,
                AutomaticOnnx = false, Tops = pinGpu ? rates.Gpu : rates.Npu
            };
        }

        // A warm model still receives the example's feeds and returns every output.
        long transferred = work.FeedBytes + work.OutputBytes + (pair.CachePreference > 0 ? 0 : work.WeightBytes);
        seconds += TransferSeconds(transferred, pair.Mbps, pair.Latency);
        return pair with { GraphRate = 1 / (1 + seconds) };

        double Time(KernelTiming[] timings, double tops, double setup, bool accelerator)
        {
            var missing = work.Arithmetic;
            foreach (var sample in timings)
            {
                long cost = missing[sample.Operation];
                if (cost == 0) continue;
                if (sample.Sample(cost, accelerator).Run > 0) missing = missing.Add(sample.Operation, -cost);
            }
            if (missing == work.Arithmetic || !enough && missing != default)
                return double.PositiveInfinity;
            return RegionCalibration.EstimateSeconds(work.Arithmetic, timings, work.Operations, work.TensorBytes,
                tops * 1e12, setup, accelerator ? work.TensorBytes / 10e9 : 0, accelerator);
        }
    }

    // One send and one return. Unknown links use the same prior on physical
    // regions and classic graphs. This estimate never accounts for billed bytes.
    internal static double TransferSeconds(long bytes, double? mbps, double? latency) =>
        bytes / ((mbps is > 0 ? mbps.Value : 10) * 125000) +
        (latency is < double.MaxValue ? latency.Value : 50) * .002;
}
