using InfiniteGPU.Backend.Data;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Status = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Trigger the simulated loss of capacity only after testing parallel work.
    private enum Split
    {
        Inputs, Tensor, Layers, InputTensor, InputLayers, Auto, Adaptive, ReduceScatter, AllToAll,
        SharedLayers, SharedTensor, SharedAdaptive, InputPlan, Intervals2, Intervals3
    }
    private static readonly Split[] ExplicitSplits = [Split.Inputs, Split.Tensor, Split.Layers];
    private static readonly Split[] MoreSplits = [Split.InputTensor, Split.InputLayers, Split.Auto];
    private const long AutoTarget = 48 << 10;

    private Split[] TrialOrder(Split inputOnly, int model, Split second = Split.InputTensor, Split third = Split.InputLayers)
    {
        int scope = Personal ? 0 : _mixedOwner != null ? 1 : 2;
        Split[] splits = [inputOnly, second, third];
        int first = (scope + model) % splits.Length;
        return [.. splits[first..], .. splits[..first]];
    }

    private static int Batches(Split split) => split switch
    {
        Split.Inputs or Split.InputLayers or Split.InputTensor or Split.Adaptive => 2,
        Split.SharedLayers or Split.SharedTensor => 3,
        _ => 1
    };

    private async Task<SubtaskDto[]> SubmitMatrixAsync(Guid id, string name, Split split, AppDbContext db,
        Func<Task<TaskDto>> submit, CancellationToken ct, Func<Task>? connectProviders = null)
    {
        bool mixed = _mixedOwner != null;
        var terminal = new TaskCompletionSource<TaskDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(_http.BaseAddress!, "taskhub"),
            options => options.AccessTokenProvider = () => Task.FromResult<string?>(_token)).Build();
        void Complete(TaskDto task)
        {
            if (task.Id == id) terminal.TrySetResult(task);
        }
        hub.On<TaskDto>("TaskFailed", Complete);
        hub.On<TaskDto>("TaskCompleted", Complete);
        await hub.StartAsync(ct);
        var created = await submit();
        Check(created.Id == id && created.Personal == Personal && created.Mixed == mixed, "Unexpected task scope.");
        Console.WriteLine($"Submitted {name}, split={split}, personal={Personal}, mixed={mixed}.");
        await ConnectAfterSubmissionAsync(id, connectProviders, ct);
        TaskDto result;
        try { result = await terminal.Task.WaitAsync(TimeSpan.FromMinutes(2), ct); }
        catch (TimeoutException)
        {
            await PrintDiagnosticsAsync(db, id, ct);
            throw;
        }
        if (result.Status != Status.Completed) await PrintDiagnosticsAsync(db, id, ct);
        Check(result.Status == Status.Completed && result.Personal == Personal && result.Mixed == mixed,
            "The program did not commit every assigned stage.");
        return await ApiAsync<SubtaskDto[]>($"/api/tasks/{id:D}/subtasks?take=100", null, ct);
    }

    private async Task<(int Runs, int Remote)> VerifyMatrixAsync(AppDbContext db, Guid id, SubtaskDto[] jobs,
        Split split, string digest, int rounds, bool training, CancellationToken ct, int ranks = 2, int batches = 0,
        ModelCase? attention = null, Lease[]? assignments = null)
    {
        var leases = assignments ?? await ReadLeases(db, id).ToArrayAsync(ct);
        Check(leases.Length == jobs.Length && leases.All(l => l.ReleasedAtUtc.HasValue) &&
            leases.Select(l => l.SubtaskId).ToHashSet().SetEquals(jobs.Select(j => j.Id)) &&
            jobs.All(j => j.Status == SubtaskStatus.Completed), "Invalid distributed leases.");
        var owners = leases.ToDictionary(l => l.SubtaskId);
        if (training && split == Split.Inputs)
        {
            var reports = jobs.Select(j => (j.Id, Report: j.OutputArtifacts.Single().Training!)).ToArray();
            int remoteUpdates = 0;
            Check(reports.Length == rounds * (ranks + 1) && reports.All(r => r.Report != null),
                "Each global batch needs one checkpoint per participant and one reducer.");
            var trains = reports.Where(item => item.Report.ShardIndex >= 0).ToArray();
            Scope(trains.Select(item => owners[item.Id]));
            for (int step = 0; step < rounds; step++)
            {
                var workers = trains.Where(item => item.Report.RoundIndex == step).ToArray();
                var aggregate = reports.Single(item => item.Report.RoundIndex == step && item.Report.ShardIndex < 0);
                Check(workers.Length == ranks && workers.Select(x => x.Report.ShardIndex).Order()
                        .SequenceEqual(Enumerable.Range(0, ranks)) &&
                    workers.Select(w => owners[w.Id].DeviceId).Distinct().Count() == ranks &&
                    workers.All(x => x.Report.SampleCount == TrainingShardPlanner.ComputeRange(4, x.Report.ShardIndex, ranks).Count &&
                        x.Report.SourceSha256 == aggregate.Report.SourceSha256 &&
                        x.Report.WorkloadSha256 == aggregate.Report.WorkloadSha256), "Invalid synchronous input cohort.");
                remoteUpdates += workers.Count(w => owners[w.Id].DeviceId != owners[aggregate.Id].DeviceId);
            }
            return (trains.Length, remoteUpdates);
        }

        var plans = await ReadPlans(db, id).ToArrayAsync(ct);
        Check(plans.Length == rounds && plans.All(plan => plan.Status == ExecutionPlanStatus.Completed &&
            plan.SourceModelSha256.Equals(digest, StringComparison.OrdinalIgnoreCase) &&
            plan.Stages.Count(s => s.IsTerminal) == 1), "Unexpected plan or source graph.");
        if (split == Split.Auto)
            Check(plans.All(plan => plan.Stages.Count > 1 && plan.Stages.All(stage =>
                stage.EstimatedPeakMemoryBytes <= AutoTarget && stage.ModelSizeBytes <= AutoTarget / 2)),
                "Automatic placement did not respect the memory target.");
        if (batches == 0) batches = Batches(split);
        if (split == Split.SharedAdaptive)
        {
            batches = plans.Single().MicroBatchCount;
            Check(batches is >= 2 and <= 3, "The compiler did not exploit independent samples.");
        }
        if (split is Split.Adaptive or Split.SharedAdaptive)
            Check(plans.All(plan => plan.Stages.Count == 1 && plan.MicroBatchCount == batches),
                "The implicit compilation did not select independent samples.");
        var worker = leases.Where(l => l.ExecutionStageId.HasValue).ToArray();
        Check(worker.Length == plans.Sum(p => p.Stages.Count) * batches && worker.Length + rounds == jobs.Length,
            "Each stage and compiler requires one lease.");
        Scope(worker);
        if (attention != null) await VerifyHeadBandsAsync(attention, plans.Single(), worker, jobs, ct);
        var stages = jobs.Where(j => j.ExecutionSpec?.Partition != null)
            .ToDictionary(j => j.ExecutionSpec!.Partition!.PartitionKey);
        int remote = 0;
        foreach (var stage in stages.Values)
        {
            var partition = stage.ExecutionSpec!.Partition!;
            if (!partition.IsTerminal)
                Check(stage.OutputArtifacts.Count > 0 && stage.OutputArtifacts.All(a =>
                    a.FileFormat == "igt" && TrainingShardPlanner.IsDigest(a.Sha256)),
                    "Missing hashed activation or adjoint.");
            foreach (string key in partition.InputPartitionKeys)
            {
                Check(stages[key].ExecutionSpec!.Shard!.Index == stage.ExecutionSpec.Shard!.Index,
                    "A dependency crossed the microbatch boundary.");
                if (owners[stages[key].Id].DeviceId != owners[stage.Id].DeviceId) remote++;
            }
        }
        Check(stages.Count == worker.Length, "Missing execution stage metadata.");
        if (training && batches > 1)
        {
            // Report the opportunity for reuse separately from actual HTTP
            // traffic. Equal stage descriptors must land on the same PC.
            var vertices = plans.SelectMany(plan => plan.Stages).ToDictionary(stage => stage.Id);
            var repeated = worker.Select(item => (item.DeviceId, Stage: vertices[item.ExecutionStageId!.Value]))
                .GroupBy(item => (item.DeviceId, item.Stage.ModelSha256))
                .SelectMany(group => group.Select(item => item.Stage).DistinctBy(stage => stage.Id).Skip(1))
                .ToArray();
            Console.WriteLine($"Verified matching stages, repeats={repeated.Length}, " +
                $"materializedBytes={repeated.Sum(stage => stage.ModelSizeBytes)}.");
            foreach (var plan in plans)
            {
                Guid terminal = plan.Stages.Single(s => s.IsTerminal).Id;
                var terminals = stages.Values.Where(item => owners[item.Id].ExecutionStageId == terminal).ToArray();
                var owner = terminals.Single(item => item.ExecutionSpec!.RunMode == "training-step");
                Check(terminals.Length == batches && owner.ExecutionSpec!.Shard!.Index == batches - 1 &&
                    terminals.Where(item => item.Id != owner.Id).All(item => item.OutputArtifacts is
                        [{ TensorName: SgdMicroBatchDto.Output }]) &&
                    terminals.Select(item => item.ExecutionSpec!.Shard!.Index).Order().SequenceEqual(Enumerable.Range(0, batches)),
                    "Every gradient must have exactly one producer and one commit owner.");
                remote += terminals.Count(item => item.Id != owner.Id && owners[item.Id].DeviceId != owners[owner.Id].DeviceId);
            }
            Check(remote > 0, "No training activation or gradient crossed a PC boundary.");
        }
        if (split is Split.SharedLayers or Split.SharedTensor or Split.SharedAdaptive)
        {
            var layout = plans.Single().Stages.ToDictionary(s => s.Id);
            foreach (var item in stages.Values)
            {
                var vertex = layout[owners[item.Id].ExecutionStageId!.Value];
                var inputs = System.Text.Json.JsonSerializer.Deserialize<string[]>(vertex.InputNamesJson)!;
                var sliced = inputs.Where(name => name is "x" or "skip").ToArray();
                Check(item.ExecutionSpec!.SliceInputs == (sliced.Length > 0) &&
                    item.ExecutionSpec.SliceInputNames.SequenceEqual(sliced),
                    "A stage sliced a shared tensor or an intermediate activation.");
            }
        }
        if (split is Split.Tensor or Split.InputTensor or Split.SharedTensor)
            Check(stages.Values.Count(j => j.ExecutionSpec!.Partition!.InputPartitionKeys.Count > 1) >= batches * rounds,
                "Tensor stages are sequential.");
        if (split is Split.ReduceScatter or Split.AllToAll)
        {
            var layout = plans.Single().Stages.OrderBy(s => s.Index).ToArray();
            static string[] Names(string json) => System.Text.Json.JsonSerializer.Deserialize<string[]>(json)!;
            Check(layout.Length == 5 && layout.Select(s => s.TopologyLevel).SequenceEqual([0, 0, 1, 1, 2]),
                "The exchange acquired an extra gather stage.");
            var sent = layout[..2].SelectMany(s => Names(s.OutputNamesJson)).ToArray();
            var delivered = layout[2..4].SelectMany(s => Names(s.InputNamesJson)).ToArray();
            Check(sent.Length == 4 && sent.Distinct().Count() == 4 && sent.Order().SequenceEqual(delivered.Order()) &&
                layout[..2].All(stage => layout[2..4].All(next =>
                    Names(stage.OutputNamesJson).Intersect(Names(next.InputNamesJson)).Count() == 1)),
                "An exchange duplicated or omitted a fragment.");
        }
        if (split is Split.Tensor or Split.Layers or Split.Auto or Split.ReduceScatter or Split.AllToAll)
            Check(remote > 0, "No activation crossed provider processes.");
        return (worker.Length, remote);

        void Scope(IEnumerable<Lease> assignments)
        {
            var active = assignments.ToArray();
            bool local = active.Any(l => l.ProviderUserId == "onnx-requester");
            bool network = active.Any(l => l.ProviderUserId != "onnx-requester");
            Check(Personal ? local && !network : _mixedOwner != null ? local && network : !local && network,
                "Assignment escaped the requested execution mode.");
            int devices = active.Select(l => l.DeviceId).Distinct().Count();
            Check(devices >= 2, "A single provider executed the entire graph.");
            Console.WriteLine($"Verified assignment scope, devices={devices}, runs={active.Length}, " +
                $"local={active.Count(l => l.ProviderUserId == "onnx-requester")}, leases={leases.Length}.");
        }
    }
}
