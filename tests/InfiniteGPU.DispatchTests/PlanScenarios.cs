using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private void Configuration()
    {
        var origin = new Uri("https://app.example.invalid");
        Require(BridgeOrigin.IsFrontend("https://app.example.invalid/finance", origin));
        Require(!BridgeOrigin.IsFrontend("https://app.example.invalid.attacker.invalid/", origin));
        Require(!BridgeOrigin.IsFrontend("https://app.example.invalid:444/finance", origin));
        Require(!BridgeOrigin.IsFrontend("https://guest@app.example.invalid/finance", origin));
        Require(!BridgeOrigin.IsFrontend("https://@app.example.invalid/finance", origin));
        foreach (var separator in new[] { "?", "#" })
        {
            var link = new Uri($"infinitegpu://reset-password{separator}email=user%2Btest%40example.invalid&token=t%2B%2F%3D");
            var target = Present(BridgeOrigin.ResetDestination(link, origin));
            Require(target.Query.Length == 0 && target.AbsolutePath == "/reset-password");
            Require(target.Fragment == "#email=user%2Btest%40example.invalid&token=t%2B%2F%3D");
            Require(BridgeOrigin.IsFrontend(target.AbsoluteUri, origin));
        }
        Require(BridgeOrigin.ResetDestination(new Uri("infinitegpu://@reset-password?token=x"), origin) == null);
        Require(BridgeOrigin.ResetDestination(new Uri("infinitegpu://reset-password.evil.invalid?token=x"), origin) == null);
        Require(BridgeOrigin.ResetDestination(new Uri("infinitegpu://reset-password:999?token=x"), origin) == null);
        Require(BridgeOrigin.StripeDestination("https://connect.stripe.com/setup/test") != null);
        foreach (var untrusted in new[] { "https://connect.stripe.com.evil.invalid/", "https://connect.stripe.com:9999/",
            "https://guest@connect.stripe.com/", "http://connect.stripe.com/", "file:///test", "https://@connect.stripe.com/" })
            Require(BridgeOrigin.StripeDestination(untrusted) == null);

        static DispatchOptions OptionsFor(IConfiguration settings)
        {
            using var provider = new ServiceCollection().AddDispatch(settings).BuildServiceProvider();
            return provider.GetRequiredService<IOptions<DispatchOptions>>().Value;
        }

        var custom = new ConfigurationBuilder().AddInMemoryCollection(database.Settings.AsEnumerable())
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Dispatch:BatchSize"] = "12" }).Build();
        Require(OptionsFor(custom).BatchSize == 12);
        custom["Dispatch:LeaseSeconds"] = "1";
        try
        {
            OptionsFor(custom);
            throw new InvalidOperationException("Accepted invalid lease duration.");
        }
        catch (OptionsValidationException) { }
        try
        {
            OptionsFor(new ConfigurationBuilder().Build());
            throw new InvalidDataException("Accepted missing Dispatch settings.");
        }
        catch (InvalidOperationException) { }
        Console.WriteLine("OK base configuration, override, invalid option and missing section.");
    }

    private static ExecutionPlanSubmissionDto Plan(Subtask job, WorkerLease lease, KernelProfileDto? observed = null)
    {
        var stages = new List<ExecutionStageSubmissionDto>();
        for (int i = 0; i < 2; ++i)
        {
            stages.Add(new ExecutionStageSubmissionDto
            {
                Index = i, TopologyLevel = i, EstimatedPeakMemoryBytes = GiB, ModelSizeBytes = 1024,
                ModelBlobUri = ArtifactReference.Create(job.TaskId, job.Id, TaskUploadFileType.PlanStage, $"stage-{i}", "onnx"),
                ModelSha256 = new string('a', 64), IsTerminal = i == 1, PredecessorIndices = i == 1 ? [0] : [],
                InputNames = [i == 0 ? "input" : "layer/0:hidden"], OutputNames = [i == 0 ? "layer/0:hidden" : "token"]
            });
        }
        return new ExecutionPlanSubmissionDto
        {
            TaskId = job.TaskId, CompilerSubtaskId = job.Id, LeaseId = lease.LeaseId,
            SourceModelSha256 = new string('c', 64), SourceKernelProfile = observed, Stages = stages
        };
    }

    private async Task PlanAsync()
    {
        await using var db = database.Open();
        var plans = new ExecutionPlanService(db, database.Clock);
        var service = database.Service(db, plans: plans);
        var primary = await ConnectAsync(db, "plan-primary");
        var secondary = await ConnectAsync(db, "plan-secondary", Other);

        var task = Jobs();
        var compiler = task.Subtasks.Single();
        compiler.BatchGroupId = null;
        compiler.ExecutionSpecJson = """{"runMode":"compile","partitioning":{"enabled":true,"requestedStageCount":2,"microBatchCount":1}}""";
        compiler.Params = """{"inference":{"bindings":[{"tensorName":"input","payloadType":"Text","payload":"hello"}],"outputs":[{"tensorName":"token","payloadType":"Text"}]}}""";
        db.Tasks.Add(task);
        await SaveAsync(db);

        var first = await AcceptAsync(service, compiler, primary);
        Advance(10);
        Require(await service.CompleteSubtaskAsync(first, Result(first, device: "compiler-cpu", outputs: Array.Empty<object>()), _ct) is null);
        var firstPlan = Plan(compiler, first);
        await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Other, firstPlan, _ct));
        Require((await plans.SubmitAsync(Provider, firstPlan, _ct)).Status == ExecutionPlanStatus.Ready);
        Require(await TestQueries.Count(db, task.Id, SubtaskStatus.Pending, _ct) == 0);
        Require(await service.FailSubtaskAsync(first, _ct) is { WasReassigned: true });

        var retry = await AcceptAsync(service, compiler, secondary);
        Advance(10);
        var compiled = Result(retry, device: "compiler-cpu", outputs: Array.Empty<object>());
        Require(await service.CompleteSubtaskAsync(retry, compiled, _ct) is null);
        var secondPlan = Plan(compiler, retry);
        await plans.SubmitAsync(Other, secondPlan, _ct);
        await plans.SubmitAsync(Other, secondPlan, _ct);
        Require(await service.CompleteSubtaskAsync(retry, compiled, _ct) is { TaskCompleted: false });
        Require(await TestQueries.Count(db, task.Id, SubtaskStatus.Pending, _ct) == 1);

        var root = Present(await service.ClaimNextSubtaskAsync(Provider, primary.Id, _ct));
        Require(root.Subtask.TaskId == task.Id && root.Subtask.ExecutionStageId.HasValue);
        var rootLease = Lease(root);
        Advance(10);
        var reference = ArtifactReference.Create(task.Id, root.Subtask.Id, TaskUploadFileType.Output, "layer/0:hidden", "igt");
        SubmitResultDto ReportWith(string digest) => Result(rootLease, outputs: new[]
        {
            new { tensorName = "layer/0:hidden", payloadType = "Binary", fileUrl = reference, format = "igt", sha256 = digest }
        });
        var before = await TestQueries.Balance(db, Provider, _ct);
        await ThrowsAsync<InvalidOperationException>(() => service.CompleteSubtaskAsync(rootLease, ReportWith("invalid"), _ct));
        Require(await TestQueries.Balance(db, Provider, _ct) == before);
        Require((await TestQueries.State(db, root.Subtask.Id, _ct)) is { LiveLeases: 1, Earnings: 0, Debits: 0 });
        Require(await service.CompleteSubtaskAsync(rootLease, ReportWith(new string('e', 64)), _ct) is { TaskCompleted: false });
        var terminal = Present(await service.ClaimNextSubtaskAsync(Other, secondary.Id, _ct));
        Require(terminal.Subtask.TaskId == task.Id && terminal.Subtask.Params.Contains("layer", StringComparison.Ordinal));
        var last = Lease(terminal);
        Advance(10);
        Require(await service.CompleteSubtaskAsync(last, Result(last), _ct) is { TaskCompleted: true });
        Require(await TestQueries.Count(db, task.Id, SubtaskStatus.Completed, _ct) == 3);
        Console.WriteLine("OK compiler lease binding, replacement, delayed roots, invalid intermediate rollback and successor release.");
    }

    private async Task TrainingRollbackAsync()
    {
        await using var db = database.Open();
        var worker = await ConnectAsync(db, "training-rollback");
        var service = database.Service(db);
        var training = Jobs(2, type: TaskType.Train);
        foreach (var job in training.Subtasks) job.ExecutionSpecJson = """{"runMode":"training"}""";
        db.Tasks.Add(training);
        await SaveAsync(db);
        var item = training.Subtasks.First();
        var lease = await AcceptAsync(service, item, worker);
        Advance(10);
        var malformed = Result(lease, outputs: new[]
        {
            new { tensorName = "updated_weights", payloadType = "Binary", format = "ckpt",
                fileUrl = ArtifactReference.Create(training.Id, item.Id, TaskUploadFileType.CheckpointShard, "worker-0", "ckpt"),
                training = new { samples = 1 } }
        });
        var before = await TestQueries.Balance(db, Provider, _ct);
        await ThrowsAsync<InvalidOperationException>(() => service.CompleteSubtaskAsync(lease, malformed, _ct));
        Require(await TestQueries.Balance(db, Provider, _ct) == before);
        Require((await TestQueries.State(db, item.Id, _ct)) is { LiveLeases: 1, Earnings: 0, Debits: 0 });
        Require(await service.CancelTaskAsync(training.Id, Requester, _ct));
        Console.WriteLine("OK rejected training checkpoint rolls back both balances, job and lease.");
    }
}
