using System.Text.Json;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Subtasks;
using OutputBinding = InfiniteGPU.Backend.Features.Tasks.Commands.CreateTaskCommand.InferenceParameters.OutputBinding;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task IterationPlanAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        var plans = new ExecutionPlanService(db, database.Clock, dispatch: database.Options);
        foreach (int retired in new[] { 4, 5, 7 })
            Require(DispatchStore.CompilerTensorLimit(13, retired) == null);
        Require(DispatchStore.CompilerTensorLimit(null, 6) == null);
        Require(DispatchStore.CompilerTensorLimit(StagePorts.MaximumMiB, 6) == null);
        var service = database.Service(db, plans: plans, inference: Options.Create(new InferenceOptions { MaxInputMiB = 13 }));
        var primary = await ConnectAsync(db, "loop-compiler", Provider, Hardware(available: 3 * GiB));
        var peer = await ConnectAsync(db, "loop-initial", Other, Hardware());
        var decoder = await ConnectAsync(db, "loop-decoder", Other, DecoderOnly());
        var devices = new List<WorkerConnection> { primary, peer, decoder };
        foreach (var pc in devices) LiveWorkers.Register(pc);
        try
        {
            int ordinaryReads = -1;
            foreach (var (count, repeat, invariant) in new[] { (4, false, false), (4, true, true), (9, true, false) })
            {
                var job = Jobs();
                var compiler = job.Subtasks.Single();
                compiler.BatchGroupId = null;
                var kernel = count == 9
                    ? new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.ControlFlow, (1 << 1) | (1 << 7) | (1 << 9))
                    : null;
                compiler.ExecutionSpecJson = JsonSerializer.Serialize(new
                {
                    runMode = "compile", partitioning = new { enabled = true, requestedStageCount = count, microBatchCount = 1 },
                    kernelProfile = kernel
                }, PlanGraph.Json);
                compiler.Params = """{"inference":{"bindings":[{"tensorName":"input","payloadType":"Text","payload":"hello"}],"outputs":[{"tensorName":"token","payloadType":"Text"}]}}""";
                db.Tasks.Add(job);
                await SaveAsync(db);

                Require(await service.AcceptSubtaskAsync(compiler.Id, Other, decoder.Id, _ct) == null);

                var granted = Present(await service.AcceptSubtaskAsync(compiler.Id, Provider, primary.Id, _ct));
                Require(granted.AllowIterationReuse && granted.CompilerTensorBytes == (13 << 20));
                var model = SubtaskMapping.CreateDto(granted.Subtask, allowIterationReuse: granted.AllowIterationReuse);
                Require(model.ExecutionSpec is { AllowIterationReuse: true, Compilation: null });
                Require(SubtaskMapping.CreateDto(granted.Subtask).ExecutionSpec is { AllowIterationReuse: false });
                var lease = Lease(granted);
                var proposal = IterationSubmission(compiler, lease, count, repeat, invariant);
                foreach (int retired in new[] { 4, 5, 7 })
                    await ThrowsAsync<ArgumentException>(() =>
                    {
                        PlanGraph.ValidateContract(proposal, compiler.ExecutionSpecJson, compiler.Params, retired);
                        return Task.CompletedTask;
                    });
                var required = KernelProfileDto.Merge(kernel, proposal.SourceKernelProfile);
                if (repeat && count == 4)
                {
                    VerifyIntervalOutputs(compiler, proposal);
                    var annotated = Present(PlanGraph.BindSlices(compiler.ExecutionSpecJson, null, stages: proposal.Stages));
                    Require(Present(PlanGraph.Metadata(annotated).StageWork).SequenceEqual(
                        proposal.Stages.OrderBy(s => s.Index).Select(s => s.Work)));
                    // A fresh compiler can choose different cuts or return no estimate.
                    // Its predecessor must never affect the new stage's ranking.
                    var cleared = Present(PlanGraph.BindSlices(annotated, null));
                    Require(PlanGraph.Metadata(cleared).StageWork == null && PlanGraph.BindSlices(cleared, null) == null);
                    foreach (string fault in new[] { "ports", "uri", "name" })
                    {
                        var bad = IterationSubmission(compiler, lease, count, true, invariant, fault);
                        await ThrowsAsync<ArgumentException>(() =>
                        {
                            ExecutionPlanValidator.Validate(bad);
                            return Task.CompletedTask;
                        });
                    }
                    foreach (string fault in new[] { "owner", "digest", "memory", "length", "inputs", "outputs",
                        "source", "ordinal", "original", "program", "frame", "parent", "work", "invalid-work" })
                    {
                        var bad = IterationSubmission(compiler, lease, count, true, invariant, fault);
                        await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, bad, _ct));
                    }

                    // The initial high-memory offer has left. The surviving physical PC
                    // cannot load the program, and the large decoder-only offer is ineligible.
                    LiveWorkers.Remove(peer);
                    await ThrowsAsync<InvalidOperationException>(() => plans.SubmitAsync(Provider, proposal, _ct));
                    Require(!await db.ExecutionPlans.AnyAsync(p => p.Id == compiler.Id, _ct));
                    var replacement = await ConnectAsync(db, "loop-replacement", Provider, Hardware());
                    devices.Add(replacement);
                    LiveWorkers.Register(replacement);
                }

                database.Sql.Reset();
                if (repeat) database.Sql.CaptureSelectTag = "Dispatch.Offers";
                Require((await plans.SubmitAsync(Provider, proposal, _ct)).Status == ExecutionPlanStatus.Ready);
                var statements = database.Sql.Statements;
                int offers = statements.Count(IsOffers);
                int reads = statements.Count(sql => sql.StartsWith("SELECT", StringComparison.Ordinal) || IsOffers(sql));
                Require(offers == (repeat ? 1 : 0));
                if (!repeat) ordinaryReads = reads;
                else
                {
                    Require(reads == ordinaryReads + 1);
                    await database.Sql.InspectPlanAsync($"iteration-{count}", db, _ct);
                }
                database.Sql.Reset();
                Require((await plans.SubmitAsync(Provider, proposal, _ct)).Status == ExecutionPlanStatus.Ready);
                Require(!database.Sql.Statements.Any(IsOffers));
                if (count == 4 && repeat) LiveWorkers.Register(peer);
                Advance(10);
                var result = Result(lease, device: "compiler-cpu", outputs: Array.Empty<object>());
                Require(await service.CompleteSubtaskAsync(lease, result, _ct) is { TaskCompleted: false });
                var previous = Guid.Empty;
                var seed = Guid.Empty;
                foreach (var stage in proposal.Stages.OrderBy(s => s.Index))
                {
                    var row = Present(await PendingSgd(db, job.Id, _ct));
                    Require(row.OnnxModelBlobUri == stage.ModelBlobUri);
                    Require(PlanGraph.Metadata(row.ExecutionSpecJson).KernelProfile ==
                        KernelProfileDto.WithWork(required, stage.Work));
                    if (repeat)
                    {
                        Require(row.ExecutionSpecJson.Contains(IterationProgram.Marker, StringComparison.Ordinal));
                        if (count == 9) Require(required is { CpuOnly: true } &&
                            (required.Operators & KernelProfileDto.ControlFlow) != 0);
                        Require(await service.AcceptSubtaskAsync(row.Id, Other, decoder.Id, _ct) == null);
                        if (stage.Index > 0) CheckIterationInputs(row, stage, seed, previous);
                    }
                    var execution = Present(await service.AcceptSubtaskAsync(row.Id, peer.ProviderId, peer.Id, _ct));
                    Require(execution.CompilerTensorBytes == null);
                    var running = Lease(execution);
                    Advance(3);
                    if (repeat && stage.Index == 2)
                    {
                        Require(await service.FailSubtaskAsync(running, _ct) is { WasReassigned: true });
                        var stale = running;
                        running = await AcceptAsync(service, row, devices[^1]);
                        Require(await service.CompleteSubtaskAsync(stale, StageOutput(stale), _ct) == null);
                        Advance(3);
                    }
                    var completed = StageOutput(running);
                    var ack = Present(await service.CompleteSubtaskAsync(running, completed, _ct));
                    Require(ack.TaskCompleted == stage.IsTerminal && !ack.Replay);
                    Require(await service.CompleteSubtaskAsync(running, completed, _ct) is { Replay: true });
                    Require(await TestQueries.State(db, row.Id, _ct) is { LiveLeases: 0, Earnings: 1, Debits: 1 });
                    if (stage.Index == 0) seed = row.Id;
                    previous = row.Id;
                    SubmitResultDto StageOutput(WorkerLease grant) => stage.IsTerminal
                        ? Result(grant, duration: 3)
                        : Result(grant, duration: 3, outputs: stage.OutputNames.Select(name => new
                        {
                            tensorName = name, payloadType = "Binary", format = "igt", sha256 = new string('6', 64),
                            fileUrl = ArtifactReference.Create(job.Id, row.Id, TaskUploadFileType.Output, name, "igt")
                        }).ToArray());
                }
                Require(await TestQueries.Count(db, job.Id, SubtaskStatus.Completed, _ct) == count + 1);
                Console.WriteLine($"PASS bounded iterations stages={count} repeat={repeat} invariant={invariant} " +
                    $"selects={reads} offerPages={offers} duplicateOfferPages=0, one receipt and debit per stage.");
                if (count == 4 && repeat)
                    Console.WriteLine("PASS per-stage graph estimates, stable repeated body, replacement cleanup and CPU-only compile.");
            }
        }
        finally
        {
            foreach (var pc in devices) LiveWorkers.Remove(pc);
        }

        static bool IsOffers(string sql) => sql.StartsWith("-- Dispatch.Offers", StringComparison.Ordinal);
    }

    private static void VerifyIntervalOutputs(Subtask compiler, ExecutionPlanSubmissionDto proposal)
    {
        Require(PlanGraph.HasExplicitOutputs(compiler.Params));
        Require(!PlanGraph.HasExplicitOutputs("{}"));
        Require(!PlanGraph.HasExplicitOutputs("invalid"));
        var source = PlanGraph.ReadParameters(compiler.Params);
        foreach (var name in new[] { "", "cursor", "condition" })
        {
            OutputBinding[] outputs = name.Length == 0 ? [] : [source.Outputs[0] with { TensorName = name }];
            var parameters = JsonSerializer.Serialize(new { inference = source with { Outputs = outputs } }, PlanGraph.Json);
            Require(PlanGraph.HasExplicitOutputs(parameters) == (name.Length != 0));
            try { PlanGraph.ValidateContract(proposal, compiler.ExecutionSpecJson, parameters, 6); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("The terminal exposed private recurrence controls.");
        }
    }

    private static void CheckIterationInputs(Subtask work, ExecutionStageSubmissionDto stage, Guid initial, Guid previous)
    {
        var input = PlanGraph.ReadParameters(work.Params).Bindings;
        Require(input.Count == stage.InputNames.Count);
        string[] ports = ["first", "zero", "active", "skip"];
        for (int i = 0; i < input.Count; ++i)
        {
            Require(input[i].TensorName == ports[i]);
            Require(ArtifactReference.IsFor(input[i].FileUrl!, work.TaskId, ports[i] == "skip" ? initial : previous,
                TaskUploadFileType.Output, stage.InputNames[i], "igt"));
        }
    }

    private static ExecutionPlanSubmissionDto IterationSubmission(Subtask compiler, WorkerLease lease, int count,
        bool repeat, bool invariant, string? fault = null)
    {
        Guid task = compiler.TaskId;
        var stages = new List<ExecutionStageSubmissionDto>();
        string[] initial = ["first", "zero", "active"];
        string[] carry = ["token", "cursor", "condition"];
        string[] capture = invariant ? ["skip"] : [];
        string[] seed = [.. initial, .. capture];
        for (int i = 0; i < count; ++i)
        {
            int owner = repeat && i != 0 ? 1 : i;
            Guid source = fault == "owner" && i >= 1 ? Guid.NewGuid() : compiler.Id;
            if (i == 3 && fault == "program") owner = i;
            string[] input = i == 0 ? ["input"] : i == 1 ? seed : [.. stages[i - 1].OutputNames, .. capture];
            string[] output = i == 0 ? seed : repeat || i == count - 1 ? carry : [$"next{i}", $"cursor{i}", $"active{i}"];
            int[] parents = i == 0 ? [] : i == 1 || !invariant ? [i - 1] : [0, i - 1];
            switch (i, fault)
            {
                case (0, "ports"): output = Enumerable.Range(0, StagePorts.MaximumCount).Select(n => $"wire{n}").ToArray(); break;
                case (0, "uri"): output = [new string('名', 512)]; break;
                case (0, "name"): output = [new string('x', 513)]; break;
                case (1, "source"): input = ["input", .. seed[1..]]; break;
                case (2, "original"): input = ["input", .. input[1..]]; break;
                case (2, "inputs"): (input[0], input[1]) = (input[1], input[0]); break;
                case (2, "outputs"): output = ["token", "cursor", "corrupt"]; break;
                case (2, "frame"): input = input[1..]; break;
                case (2, "parent"): parents = [1]; break;
                case (3, "ordinal"): parents = [0, 1]; break;
            }
            stages.Add(new ExecutionStageSubmissionDto
            {
                Work = count != 4 ? null : new GraphWorkloadDto(LargeWork, 4096,
                    fault == "invalid-work" ? 0 : owner + 1,
                    default(Fp32Workload).Add(owner == 0 || fault == "work" && i == 2 ? "Gemm" : "MatMul", LargeWork)),
                Index = i, TopologyLevel = i, ModelSizeBytes = i == 2 && fault == "length" ? 1023 : 1024,
                EstimatedPeakMemoryBytes = i == 0 ? GiB : i == 2 && fault == "memory" ? 4 * GiB - 1 : 4 * GiB,
                ModelBlobUri = ArtifactReference.Create(task, source, TaskUploadFileType.PlanStage, $"stage-{owner}", "onnx"),
                ModelSha256 = new string(i == 2 && fault == "digest" ? 'c' : i == 0 ? 'a' : 'b', 64),
                InputNames = input, OutputNames = output, PredecessorIndices = parents, IsTerminal = i == count - 1
            });
        }
        // Submission order is immaterial. The server validates and dispatches by ordinal.
        return new()
        {
            TaskId = task, CompilerSubtaskId = compiler.Id, LeaseId = lease.LeaseId,
            SourceKernelProfile = count == 9 ? new KernelProfileDto(KernelProfileDto.Revision,
                KernelProfileDto.SpecializedShapes, 1 << 1) { CpuOnly = true } : null,
            SourceModelSha256 = new string('b', 64), MicroBatchCount = 1, Stages = stages.AsEnumerable().Reverse().ToArray()
        };
    }
}
