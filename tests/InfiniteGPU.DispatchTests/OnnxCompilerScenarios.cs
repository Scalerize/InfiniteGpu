using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task OnnxCompilerPlacementAsync(AppDbContext db)
    {
        var job = Jobs(ram: 4 * GiB);
        job.RequiredDiskBytes = 2 * GiB;
        var onnx = new InferenceOptions { MaxExternalModelGiB = 128 };
        var price = new RateCard().Compute(1, job.RequiredRamBytes, 0, false, false);
        var workers = new List<WorkerConnection>();
        var small = Hardware(available: 2 * GiB, protocol: HardwareCapabilitiesDto.TensorProtocol);

        async Task<WorkerConnection> Register(string owner, HardwareCapabilitiesDto hardware)
        {
            var pc = await ConnectAsync(db, $"onnx-{workers.Count}", owner, hardware);
            workers.Add(pc);
            LiveWorkers.Register(pc);
            return pc;
        }

        async Task<OnnxCompilerAdmission.Placement?> Choose(RunTarget target, int examples = 1, bool inspect = false)
        {
            database.Sql.Reset();
            if (inspect) database.Sql.CaptureSelectTag = "Dispatch.Offers";
            var plan = await OnnxCompilerAdmission.SelectAsync(db, job, new RunContext { Target = target },
                price, null, 1024, examples, _limits, onnx, _ct);
            var sql = database.Sql.Statements.Single();
            Require(sql.StartsWith("-- Dispatch.Offers") && sql.Contains("[ProtocolVersion]") &&
                !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]"));
            if (inspect) await database.Sql.InspectPlanAsync($"ONNX offers ({workers.Count} PCs)", db, _ct);
            return plan;
        }

        try
        {
            var first = await Register(Provider, small);
            var chosen = Present(await Choose(RunTarget.Network, inspect: true));
            Require(chosen.Spec.StartsWith(OnnxCompilerAdmission.SpecPrefix, StringComparison.Ordinal) &&
                chosen.RamBytes == (long)(2 * GiB * job.ResourceSafetyFactor));
            var legacy = await Register(Other, Hardware(available: 2 * GiB, protocol: 3));
            for (int i = 0; i < 30; i++) await Register(Provider, small);
            var batch = Present(await Choose(RunTarget.Network, 1024, inspect: true));
            Require(batch.RamBytes == chosen.RamBytes && batch.Spec.Contains("\"maxStages\":4"));
            var work = job.Subtasks.Single();
            work.ExecutionSpecJson = chosen.Spec;
            work.RequiredRamBytes = chosen.RamBytes;
            work.BatchGroupId = null;
            db.Tasks.Add(job);
            await SaveAsync(db);
            foreach (var pcs in new[] { new[] { first.Id, legacy.Id }, workers.Select(pc => pc.Id).ToArray() })
            {
                database.Sql.Reset();
                var offers = await DispatchQueries.Candidates(db, pcs, work.Id, "", Now, 128, 128, 64, null, false, null)
                    .ToArrayAsync(_ct);
                Require(offers.Length == pcs.Length - 1 && offers.All(c => c.DeviceId != legacy.Id));
                var sql = database.Sql.Statements.Single();
                Require(sql.Contains("[ProtocolVersion]") && sql.Contains("[ExecutionSpecJson]") &&
                    sql.Contains("ORDER BY") && !sql.Contains("[Params]"));
            }
            await Register(Requester, Hardware(available: 8 * GiB, protocol: 4) with { PersonalOnly = true });
            Require(await Choose(RunTarget.Mixed) == null && await Choose(RunTarget.Personal) == null &&
                await Choose(RunTarget.Network) != null);
            job.RequiredRamBytes = 12 * GiB;
            Require(Present(await Choose(RunTarget.Personal)).RamBytes == (long)(8 * GiB * job.ResourceSafetyFactor));
            Require(Present(await Choose(RunTarget.Mixed)).RamBytes == (long)(8 * GiB * job.ResourceSafetyFactor));
            var package = new OnnxPackageDto("test/weights", new string('a', 40), "model.onnx", 65536, null, 90 * GiB);
            database.Sql.Reset();
            var remote = Present(await OnnxCompilerAdmission.SelectAsync(db, job, null, price, null, 1024, 1,
                _limits, onnx, _ct, package));
            Require(remote.RamBytes < GiB && database.Sql.Statements.Length == 0);
            await ThrowsAsync<AdmissionException>(() => OnnxCompilerAdmission.SelectAsync(db, job, null, price,
                null, 1024, 1, _limits, onnx, _ct, package with { WeightBytes = 128 * GiB }));
            await ThrowsAsync<AdmissionException>(() => OnnxCompilerAdmission.SelectAsync(db, job, null, price,
                null, 1024, 1, _limits, onnx, _ct, package with { GraphBytes = OnnxPackageDto.MaxGraphBytes + 1 }));
            await LegacyOnnxContractsAsync(db, first, legacy, remote.Spec);
            await ExecuteProjectedExamplesAsync(db, first, onnx);
            await ExecuteProjectedExamplesAsync(db, first, onnx, workers);
            await WaitingOnnxAsync(db, first, onnx);
            await BinaryMemoryFloorAsync(db, onnx);
            Console.WriteLine("PASS ONNX admission and candidate filtering, 1 SELECT per snapshot (1/32 PCs, 1/1024 examples), cached plans and all three scopes.");
        }
        finally { foreach (var worker in workers) LiveWorkers.Remove(worker); }
    }

    private async Task LegacyOnnxContractsAsync(AppDbContext db, WorkerConnection modern, WorkerConnection legacy,
        string pinned)
    {
        var plain = new InferenceSpec("inference", Model, TaskType.Inference);
        var compiler = plain with { RunMode = "compile", Partitioning = new() { Enabled = true } };
        var ordinary = System.Text.Json.JsonSerializer.Serialize(plain, InferenceRequest.Json);
        var explicitPlan = System.Text.Json.JsonSerializer.Serialize(compiler, InferenceRequest.Json);
        var jobs = Jobs(4);
        var items = jobs.Subtasks.ToArray();
        items[0].ExecutionSpecJson = ordinary;
        items[1].ExecutionSpecJson = explicitPlan;
        items[2].ExecutionSpecJson = pinned;
        items[3].ExecutionSpecJson = Present(OnnxCompilerAdmission.DeferredSpec(jobs, null, 0, 4, new()));
        Require(!ordinary.Contains("compilation") && !explicitPlan.Contains("compilation"));
        db.Tasks.Add(jobs);
        await SaveAsync(db);
        foreach (var item in items)
        {
            database.Sql.Reset();
            var offers = await DispatchQueries.Candidates(db, [modern.Id, legacy.Id], item.Id, "", Now, 128, 128,
                64, null, false, null).ToArrayAsync(_ct);
            Require(offers.Any(c => c.DeviceId == modern.Id) &&
                offers.Any(c => c.DeviceId == legacy.Id) == (item != items[2]));
            Require(database.Sql.Statements.Length == 1);
        }
        Console.WriteLine("PASS v3 direct, deferred inference and explicit compiler, v4 only for pinned ONNX.");
    }

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<Guid>> TerminalJobs =
        EF.CompileAsyncQuery((AppDbContext db, Guid id) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id && s.ExecutionStage!.IsTerminal)
                .OrderByDescending(s => s.ShardIndex).Select(s => s.Id));

    private async Task ExecuteProjectedExamplesAsync(AppDbContext db, WorkerConnection worker, InferenceOptions limits,
        List<WorkerConnection>? offline = null)
    {
        var id = Guid.NewGuid();
        var definition = new TemplateDefinition("onnx", Model,
            [new("input", "text")], [new("token", "text")], MaxItems: 2,
            Resources: new TaskResourceRequirementsDto { RamBytes = 4 * GiB, DiskBytes = 2 * GiB });
        var request = InferenceRequest.Create(OnnxRuns.Describe(id, definition),
            [[new("input", InferencePayloadType.Text, "one", null)],
             [new("input", InferencePayloadType.Text, "two", null)]], 65536, 1);
        var writer = new OnnxRuns(db, database.Clock, new RunContext(), database.Options, Options.Create(limits));
        if (offline != null) foreach (var pc in offline) LiveWorkers.Remove(pc);
        try
        {
            await writer.CreateAsync(Requester, "projected batch", definition, request, new OnnxWorkingSet(4 * GiB, 0),
                new RateCard().Compute(2, 8 * GiB, 0, false, false), _ct, id);
        }
        finally
        {
            if (offline != null) foreach (var pc in offline) LiveWorkers.Register(pc);
        }
        db.ChangeTracker.Clear();
        if (offline != null)
        {
            var before = await WaitingItems(db, id).ToArrayAsync(_ct);
            Require(before.Length == 2 && before.All(r => r.Batch == request.Batch &&
                r.Spec.StartsWith(OnnxCompilerAdmission.DeferredPrefix, StringComparison.Ordinal)));
            var queue = new WaitingInference(db, database.Clock, new NoOnnxCatalog(),
                new PipelineCapacityReader(db, database.Clock, database.Options), database.Options, Options.Create(limits));
            database.Sql.Reset();
            var result = await queue.RefitAsync(Guid.Empty, _ct);
            Require(result.Changed && result.Next == request.Jobs[0].Id &&
                database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.WaitingInference")) == 1);
            var after = await WaitingItems(db, id).ToArrayAsync(_ct);
            Require(after.All(r => r.Batch == null && r.Price == before[0].Price) &&
                after.Select(r => r.Id).SequenceEqual(request.Jobs.Select(j => j.Id)));
        }
        var plans = new ExecutionPlanService(db, database.Clock);
        var service = database.Service(db, plans: plans);
        foreach (var item in request.Jobs)
        {
            var assignment = Present(await service.AcceptSubtaskAsync(item.Id, worker.ProviderId, worker.Id, _ct));
            var lease = Lease(assignment);
            Require(assignment.Subtask.ExecutionSpecJson.StartsWith(OnnxCompilerAdmission.SpecPrefix, StringComparison.Ordinal));
            Advance(1);
            await plans.SubmitAsync(worker.ProviderId, new ExecutionPlanSubmissionDto
            {
                TaskId = id, CompilerSubtaskId = item.Id, LeaseId = lease.LeaseId,
                SourceModelSha256 = new string('b', 64), Stages =
                [
                    new()
                    {
                        Index = 0, TopologyLevel = 0, EstimatedPeakMemoryBytes = 1 << 20, ModelSizeBytes = 1024,
                        ModelBlobUri = ArtifactReference.Create(id, item.Id, TaskUploadFileType.PlanStage, "stage-0", "onnx"),
                        ModelSha256 = new string('c', 64), IsTerminal = true, InputNames = ["input"], OutputNames = ["token"]
                    }
                ]
            }, _ct);
            database.Sql.Reset();
            Require(await service.CompleteSubtaskAsync(lease, Result(lease, 1, "compiler-cpu", .25, Array.Empty<object>()),
                _ct) is { TaskCompleted: false });
            Require(database.Sql.Statements.Count(q => q.StartsWith("-- Onnx.PlanContext")) == 1);
        }
        var ids = await TerminalJobs(db, id).ToArrayAsync(_ct);
        Require(ids.Length == request.Jobs.Length);
        int index = ids.Length;
        foreach (var terminal in ids)
        {
            var work = Present(await service.AcceptSubtaskAsync(terminal, worker.ProviderId, worker.Id, _ct));
            var lease = Lease(work);
            Require(work.Subtask.ShardIndex == --index && work.Subtask.ShardCount == 2);
            Advance(1);
            var completed = Present(await service.CompleteSubtaskAsync(lease, Result(lease, 1, "cpu", .25,
                new[] { new { tensorName = "token", payloadType = "Text", payload = $"response-{index}" } }), _ct));
            Require(completed.TaskCompleted == (index == 0));
        }
        var results = await new TaskResultQuery(new TaskResultStore(db)).ReadAsync(Requester, id, _ct);
        Require(results is [{ Payload: "response-0" }, { Payload: "response-1" }]);
        Console.WriteLine($"PASS automatically partitioned ONNX template batch, submitted offline={offline != null}, " +
            "2 plans settled in reverse order.");
    }
}
