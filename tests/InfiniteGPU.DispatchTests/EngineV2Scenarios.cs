using System.Text.Json;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task EngineV2Async()
    {
        await SeedAsync();
        await using var db = database.Open();
        await CheckArchiveReadersAsync(db);
        var planner = new PipelineCapacityReader(db, database.Clock, database.Options);
        var workers = new List<WorkerConnection>();
        int pages = 0;
        var baseline = KernelRuntimeDto.Current;
        var profile = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.BFloat16, 1 << 16);
        Require(baseline.Supports(profile) && !baseline.Supports(profile with { Types = 1 << 8 }) &&
            !baseline.Supports(profile with { Operators = 1 << 28 }) && !baseline.Supports(profile with { Version = 0 }));
        int claim = 0;
        foreach (var runtime in new KernelRuntimeDto?[]
        {
            null, baseline with { Runtime = "0.0" },
            baseline with { CpuExtension = null }, baseline with { CpuExtension = "0.0" },
            baseline with { Profile = baseline.Profile with { Operators = KernelProfileDto.LocalFunctions } },
            baseline with { Profile = baseline.Profile with { Types = 1 << 1 } }
        })
        {
            var invalid = await ConnectAsync(db, $"kernel-{++claim}", Other,
                Hardware(protocol: HardwareCapabilitiesDto.KernelProtocol) with { KernelRuntime = runtime });
            Require(invalid.Capabilities is { ProtocolVersion: HardwareCapabilitiesDto.TensorProtocol, KernelRuntime: null });
        }
        try
        {
            foreach (var owner in new[] { Requester, Provider })
                foreach (var protocol in new[] { 4, HardwareCapabilitiesDto.CaptureProtocol })
                {
                    var worker = await ConnectAsync(db, $"engine-{owner}-{protocol}", owner,
                        ActivationHardware() with
                        {
                            ProtocolVersion = protocol,
                            KernelRuntime = protocol >= HardwareCapabilitiesDto.KernelProtocol ? KernelRuntimeDto.Current : null
                        });
                    workers.Add(worker);
                    LiveWorkers.Register(worker);
                }
            foreach (var target in new[] { RunTarget.Personal, RunTarget.Mixed, RunTarget.Network })
            {
                bool personal = target == RunTarget.Personal, mixed = target == RunTarget.Mixed;
                var permitted = workers.Where((_, i) => mixed || (i < 2) == personal).ToArray();
                var modern = permitted.Where(w => w.Capabilities!.ProtocolVersion >= HardwareCapabilitiesDto.ComponentProtocol)
                    .Select(w => w.Id).ToHashSet();
                foreach (bool components in new[] { false, true })
                {
                    database.Sql.Reset();
                    var capacity = await planner.ReadAsync(Requester, target, 0, Model, _ct, components);
                    Require(capacity.Devices(0).Select(d => d.Id).ToHashSet().SetEquals(components
                        ? modern : permitted.Select(w => w.Id)));
                    Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.Offers")) == 1);
                    pages++;
                }

                foreach (var (run, needsV2) in new (string, bool)[]
                {
                    ("pipeline", false), ("pipeline", true), ("compile", false), ("compile", true),
                    ("tensor-compile", true), ("tensor-stage", true),
                    ("kernel-compile", true), ("kernel-graph", true),
                    ("training", false), ("training", true), ("training-aggregate", true),
                    ("training-stage", true), ("training-step", true)
                })
                {
                    bool training = run.StartsWith("training", StringComparison.Ordinal);
                    var job = Jobs(type: training ? TaskType.Train : TaskType.Inference);
                    job.Personal = personal;
                    job.Mixed = mixed;
                    if (personal || mixed) job.PricingJson = "{}";
                    var item = job.Subtasks.Single();
                    item.Pipeline = run == "pipeline";
                    item.ExecutionSpecJson = run switch
                    {
                        "pipeline" => JsonSerializer.Serialize(new { runMode = run,
                            model = new { runtime = needsV2 ? PipelineBundle.ComponentRuntime : PipelineBundle.Runtime } }),
                        "compile" => JsonSerializer.Serialize(new { runMode = run,
                            compilation = new { package = new { captured = needsV2 } } }),
                        "tensor-compile" => JsonSerializer.Serialize(new { runMode = "compile",
                            partitioning = new PartitioningOptionsDto { Enabled = true, TensorParallel = true } }, PlanGraph.Json),
                        "tensor-stage" => JsonSerializer.Serialize(new { runMode = "inference", tensorParallel = true }),
                        "kernel-compile" or "kernel-graph" => JsonSerializer.Serialize(new
                            { runMode = run == "kernel-compile" ? "compile" : "inference", kernelProfile = profile }, PlanGraph.Json),
                        _ => JsonSerializer.Serialize(new { runMode = run, trainingProtocol = needsV2
                            ? HardwareCapabilitiesDto.CaptureProtocol : (int?)null })
                    };
                    db.Tasks.Add(job);
                    await SaveAsync(db);
                    database.Sql.Reset();
                    var pairs = await DispatchQueries.Candidates(db, workers.Select(w => w.Id).ToArray(),
                        item.Id, "", Now, 128, 128, 64, null, false, null).ToArrayAsync(_ct);
                    var actual = pairs.Select(c => c.DeviceId).ToHashSet();
                    if (!actual.SetEquals(needsV2 ? modern : permitted.Select(w => w.Id)))
                        throw new InvalidOperationException($"Unexpected workers for {target}, {run}, v2={needsV2} ({actual.Count}).");
                    Require(database.Sql.Statements.Length == 1);
                    pages++;
                }
            }
            Console.WriteLine($"PASS component/capture/kernel/SGD protocol and legacy compatibility, personal/mixed/network, {pages} single-query pages.");
        }
        finally
        {
            foreach (var worker in workers) LiveWorkers.Remove(worker);
        }
    }
}
