using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckGraphRankingAsync(AppDbContext db, TaskAssignmentService service, FrozenPrice price)
    {
        static HardwareCapabilitiesDto Offer(string chip, string family, long duration, double latency = 1)
        {
            var profile = Hardware(execution: chip, latency: latency);
            var baseline = new[] { "MatMul", "Gemm", "Conv" }
                .Select(s => SampleTiming(s, chip == "cpu" && s == family ? duration : 5_000_000)).ToArray();
            var sample = SampleTiming(family, duration);
            return profile with
            {
                AutomaticOnnx = chip != "cpu",
                NpuEstimatedTops = chip == "npu" ? 8 : null,
                Engines = Present(profile.Engines) with
                {
                    OnnxTimings = new(baseline, chip == "gpu" ? [sample] : [], chip == "npu" ? [sample] : [])
                }
            };
        }
        var hint = new GraphWorkloadDto(LargeWork, 1 << 20, 1, new(LargeWork, 0, 0, 0, 0))
            { FeedBytes = 4, OutputBytes = (1 << 20) - 4 };
        foreach (var invalid in new[]
        {
            hint with { Operations = 0 }, hint with { Steps = 65537 }, hint with { FeedBytes = -1 },
            hint with { OutputBytes = -1 }, hint with { OutputBytes = hint.TensorBytes + 1 },
            hint with { WeightBytes = hint.TensorBytes }, hint with { Arithmetic = new(long.MaxValue, 1, 0, 0, 0) },
            hint with { Operations = 9_007_199_254_740_992 }, hint with { Arithmetic = default }
        }) Require(KernelProfileDto.WithWork(null, invalid)?.IsValid() == false);
        Require(KernelProfileDto.WithWork(KernelRuntimeDto.Current.Profile with { CpuOnly = true }, hint)?.Work == null);

        foreach (var target in new[] { RunTarget.Network, RunTarget.Personal, RunTarget.Mixed })
        {
            var owner = target == RunTarget.Personal ? Requester : Provider;
            var gpu = await ConnectAsync(db, "classic-gpu-" + target, owner, Offer("gpu", "MatMul", 20_000));
            var npu = await ConnectAsync(db, "classic-npu-" + target, target == RunTarget.Mixed ? Requester : owner,
                Offer("npu", "Gemm", 20_000));
            var cpu = await ConnectAsync(db, "classic-cpu-" + target, owner, Offer("cpu", "Conv", 20_000));
            var timedOut = await ConnectAsync(db, "classic-expired-" + target, owner, Offer("gpu", "MatMul", 2_000));
            var hidden = await ConnectAsync(db, "classic-private-" + target, Other,
                Offer("gpu", "MatMul", 1_000) with { PersonalOnly = true });
            var expensive = await ConnectAsync(db, "classic-expensive-" + target, Other,
                Offer("gpu", "MatMul", 1_000) with { MinimumGrossHourly = 100m });
            var full = await ConnectAsync(db, "classic-full-" + target, target == RunTarget.Mixed ? Requester : owner,
                Offer("gpu", "MatMul", 1_000));
            var missing = await ConnectAsync(db, "classic-missing-" + target, owner, Hardware(tops: 100));
            var slowLink = await ConnectAsync(db, "classic-slow-link-" + target, owner,
                Offer("gpu", "MatMul", 2_000) with { NetworkUploadMbps = 1, NetworkDownloadMbps = 1 });
            List<WorkerConnection> workers = [gpu, npu, cpu, timedOut, hidden, missing, expensive, full, slowLink];
            List<(string, WorkerConnection, string)> cases = [("MatMul", gpu, "gpu"), ("Gemm", npu, "npu"), ("Conv", cpu, "cpu")];
            if (target == RunTarget.Mixed)
            {
                // Identical Gemm timings and no Attention measurements anywhere.
                // Neither condition justifies billing a public PC over the owner's NPU host.
                workers.Add(await ConnectAsync(db, "classic-equal", Provider, Offer("npu", "Gemm", 20_000)));
                cases.Add(("Attention", npu, "npu"));
            }
            foreach (var worker in workers) LiveWorkers.Register(worker);
            try
            {
                var old = Now.AddMinutes(-_limits.MaxProfileAgeMinutes - 1);
                Require(await db.Devices.Where(d => d.Id == timedOut.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.CapabilitiesMeasuredAtUtc, old), _ct) == 1);
                Require(await db.Devices.Where(d => d.Id == full.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.AvailableRamBytes, 0), _ct) == 1);
                foreach (var (family, pc, chip) in cases)
                {
                    var job = Jobs();
                    var subtask = job.Subtasks.Single();
                    var cost = hint with { Arithmetic = default(Fp32Workload).Add(family, LargeWork) };
                    subtask.ExecutionSpecJson = JsonSerializer.Serialize(new
                    {
                        runMode = "inference", kernelProfile = KernelProfileDto.WithWork(null, cost)
                    }, JsonSerializerOptions.Web);
                    if (target == RunTarget.Mixed && chip == "gpu")
                    {
                        var before = await FinancialStateAsync(db);
                        foreach (var cap in new[] { 0m, price.Maximum })
                        {
                            if (cap != 0m) await SetBalanceAsync(db, 0m);
                            try
                            {
                                await RunAdmission.SaveAsync(db, job, price, new RunContext { Target = target, Ceiling = cap }, _ct);
                                throw new InvalidOperationException("The graph estimate bypassed the cost or balance limit.");
                            }
                            catch (AdmissionException error) when (error.Status == 402) { }
                            db.ChangeTracker.Clear();
                            Require((await FinancialStateAsync(db)).Reserved == 0m);
                        }
                        await SetBalanceAsync(db, before.Balance);
                    }
                    await RunAdmission.SaveAsync(db, job, price, new RunContext { Target = target, Ceiling = price.Maximum }, _ct);
                    db.ChangeTracker.Clear();
                    decimal maximum = target == RunTarget.Personal ? 0m : price.Maximum;
                    Require((await FinancialStateAsync(db)).Reserved == maximum);
                    if (chip == "gpu")
                    {
                        var candidates = await DispatchQueries.Candidates(db, [gpu.Id, slowLink.Id], subtask.Id, "",
                            Now.AddSeconds(-_limits.SweepSeconds), 1, 2, 0, null, false, null).ToArrayAsync(_ct);
                        var regular = candidates.Single(p => p.DeviceId == gpu.Id);
                        var slow = candidates.Single(p => p.DeviceId == slowLink.Id);
                        var tiny = cost with { OutputBytes = 4 };
                        Require(GraphRanking.Score(slow, tiny) > GraphRanking.Score(regular, tiny));
                        Require(GraphRanking.Score(slow, cost) < GraphRanking.Score(regular, cost));
                        var cold = tiny with { WeightBytes = 1 << 18 };
                        Require(GraphRanking.Score(slow, cold) < GraphRanking.Score(regular, cold));
                        Require(GraphRanking.Score(slow with { CachePreference = 1 }, cold) == GraphRanking.Score(slow, tiny));
                    }
                    var other = chip == "cpu" ? gpu : cpu;
                    Require(await service.AcceptSubtaskAsync(subtask.Id, other.ProviderId, other.Id, _ct) == null);
                    Require(await service.ClaimNextSubtaskAsync(other.ProviderId, other.Id, _ct) == null);
                    Require(await service.AcceptSubtaskAsync(subtask.Id, expensive.ProviderId, expensive.Id, _ct) == null);
                    Require(await service.AcceptSubtaskAsync(subtask.Id, full.ProviderId, full.Id, _ct) == null);
                    if (target == RunTarget.Mixed && chip == "npu")
                        Require(await service.AcceptSubtaskAsync(subtask.Id, Provider, workers[^1].Id, _ct) == null);
                    Require(await service.AcceptSubtaskAsync(subtask.Id, owner, timedOut.Id, _ct) == null);
                    var trace = new SqlTrace { CaptureSelectTag = "Dispatch.GraphWork" };
                    await using var selection = database.Open(trace);
                    var grant = (await database.Service(selection).ReserveConnectedAsync(_ct)).Single();
                    var lease = Lease(grant);
                    Require(lease.SubtaskId == subtask.Id && lease.DeviceId == pc.Id, $"Wrong {target} {family} PC.");
                    var query = trace.Statements.Single(q => q.StartsWith("-- Dispatch.GraphWork"));
                    Require(query.Contains("SUBSTRING(") && !query.Contains("[HardwareCapabilitiesJson]"));
                    if (chip == "gpu") await trace.InspectPlanAsync($"classic ONNX {target} workload", selection, _ct);
                    var dto = SubtaskMapping.CreateDto(grant.Subtask);
                    var allowance = dto.ExecutionState?.AutomaticOnnx;
                    Require(dto.ExecutionSpec?.KernelProfile?.Work == cost &&
                        !dto.ResourceRequirements.ReservesAccelerator() && allowance == (chip == "cpu"
                            ? null : new AutomaticOnnxDto(chip == "gpu", chip == "npu")));
                    Advance(2);
                    // The worker is free to retain CPU even when the expected accelerator was granted.
                    var report = Result(lease, 1, chip == "gpu" || family == "Attention" ? "cpu" : chip, .1);
                    Require(Present(await service.CompleteSubtaskAsync(lease, report, _ct)).TaskCompleted);
                    var settled = await SettlementForRun(db, Requester, job.Id, _ct);
                    Require(settled.Maximum == maximum && settled.Debited <= maximum && settled.Charge == settled.Debited &&
                        (await FinancialStateAsync(db)).Reserved == 0);
                    Require(settled.Debits == (pc.ProviderId == Requester ? 0 : 1));
                }
                Console.WriteLine($"PASS classic ONNX {target} MatMul/GPU, Gemm/NPU, Conv/CPU, transfer return and cache, stale, private, over-price and full offers excluded, named and claim-next checks, local fallback and CPU ceiling.");
                if (target == RunTarget.Mixed)
                    Console.WriteLine("PASS Mixed rejects zero balance and zero ceiling. Equal timings and missing samples both choose the free PC.");
            }
            finally
            {
                foreach (var worker in workers) LiveWorkers.Remove(worker);
            }
        }
    }
}
