using System.Text.Json;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios(TestDatabase database)
{
    private const long GiB = 1L << 30;
    private const string Requester = "synthetic-requester";
    private const string Provider = "synthetic-provider";
    private const string Other = "synthetic-other";
    private const string Inactive = "synthetic-inactive";
    private const string EmptyWallet = "synthetic-empty";
    private const string Model = "https://storage.invalid/test.onnx";
    private readonly CancellationToken _ct = database.Token;
    private readonly DispatchOptions _limits = database.Options.Value;
    private DateTime Now => database.Clock.GetUtcNow().UtcDateTime;
    private void Advance(int seconds) => database.Clock.Advance(seconds);

    public async Task RunAsync()
    {
        Configuration();
        DelegationSessionChecks.Run();
        await SeedAsync();
        await RegistrationAsync();
        await PersonalDispatchAsync();
        await PersonalLanguageAsync();
        await CompletionAsync();
        await CooperativeAsync();
        await CooperativeRacesAsync();
        await ReservationSnapshotsAsync();
        await ListingsAsync();
        await ProviderDashboardAsync();
        await DeviceIdentityAsync();
        await CapacityAsync();
        await ConcurrencyAsync();
        await RecoveryAsync();
        await PlanAsync();
        await TrainingRollbackAsync();
        await FinanceAsync();
        await AuthenticationAsync();
        await TransportAsync();
    }

    private async Task SeedAsync()
    {
        await using var db = database.Open();
        db.Users.AddRange(
            new Entity.ApplicationUser { Id = Requester, Balance = 100m },
            new Entity.ApplicationUser { Id = Provider, Balance = 100m },
            new Entity.ApplicationUser { Id = Other, Balance = 100m },
            new Entity.ApplicationUser { Id = Inactive, Balance = 100m, IsActive = false },
            new Entity.ApplicationUser { Id = EmptyWallet, Balance = 0m });
        await SaveAsync(db);
    }

    private async Task SaveAsync(AppDbContext db)
    {
        await db.SaveChangesAsync(_ct);
        db.ChangeTracker.Clear();
    }

    private static HardwareCapabilitiesDto Hardware(int slots = 1, long available = 16 * GiB,
        int protocol = HardwareCapabilitiesDto.ProfileProtocol, string execution = "cpu", double tops = 8, double latency = 25, bool language = false) => new()
    {
        ProtocolVersion = protocol, SupportsLanguage = language, ExecutionProvider = execution, TotalRamBytes = 16 * GiB,
        DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
        KernelRuntime = KernelRuntimeDto.Current,
        Engines = new(WorkerEngineProfileDto.Revision)
        {
            OnnxInference = true, OnnxTraining = true, LoraTraining = language,
            AcceleratorsAllowed = execution is "gpu" or "npu", GpuVerified = execution == "gpu",
            Limits = new(16 * GiB, execution == "gpu" ? 8 * GiB : 0, 128 * GiB, null)
        },
        GpuName = execution == "gpu" ? "GPU" : null, GpuEstimatedTops = execution == "gpu" ? 8 : null,
        NpuName = execution == "npu" ? "NPU" : null, NpuVerified = execution == "npu",
        LanguageMemoryBytes = language ? 16 * GiB : 0, LanguageCacheBytes = language ? 30 * GiB : 0,
        MaxConcurrentTasks = slots, AvailableRamBytes = available, CpuEstimatedTops = tops,
        TotalVideoMemoryBytes = execution == "gpu" ? 8 * GiB : 0, AvailableVideoMemoryBytes = execution == "gpu" ? 6 * GiB : 0,
        TotalDiskBytes = 128 * GiB, AvailableDiskBytes = 32 * GiB,
        NetworkDownloadMbps = 90, NetworkUploadMbps = 40, NetworkLatencyMs = latency
    };

    private static HardwareCapabilitiesDto InferenceOnly()
    {
        var offer = Hardware();
        return offer with { Engines = Present(offer.Engines) with { OnnxTraining = false } };
    }

    private static HardwareCapabilitiesDto DecoderOnly() => Hardware(language: true) with
    {
        KernelRuntime = null,
        Engines = new(WorkerEngineProfileDto.Revision)
        {
            AcceleratorsAllowed = false, Limits = new(16 * GiB, 0, 128 * GiB, null)
        }
    };

    private async Task<WorkerConnection> ConnectAsync(AppDbContext db, string name, string user = Provider,
        HardwareCapabilitiesDto? hardware = null) =>
        Present(await database.Registry(db).JoinAsync(user, name, $"{name}-{Guid.NewGuid():N}",
            hardware ?? Hardware(), _ct));

    private Entity.Task Jobs(int count = 1, string owner = Requester, TaskType type = TaskType.Inference,
        long ram = GiB, bool api = false)
    {
        var task = new Entity.Task
        {
            UserId = owner, Type = type, Name = "Private name", CreatedAt = Now, FillBindingsViaApi = api,
            OnnxModelBlobUri = Model, RequiredRamBytes = ram
        };
        var group = Guid.NewGuid();
        for (var index = 0; index < count; index++)
        {
            task.Subtasks.Add(new Subtask
            {
                Task = task, TaskId = task.Id, CreatedAt = Now,
                BatchGroupId = group, ShardCount = count, ShardIndex = index,
                RequiredRamBytes = ram, RequiredDiskBytes = 2 * GiB,
                OnnxModelBlobUri = Model, ExecutionSpecJson = """{"runMode":"inference"}""",
                Params = """{"inference":{"inputs":[{"payload":"private"}],"outputs":[{"tensorName":"token"}]}}"""
            });
        }
        return task;
    }

    private async Task<Subtask> OneAsync(AppDbContext db, string owner = Requester,
        TaskType type = TaskType.Inference)
    {
        var task = Jobs(owner: owner, type: type);
        db.Tasks.Add(task);
        await SaveAsync(db);
        return task.Subtasks.Single();
    }

    private static WorkerLease Lease(Assignment grant) =>
        new(grant.Subtask.Id, grant.LeaseId, grant.Subtask.DeviceId!.Value,
            grant.Subtask.AssignedProviderId!, grant.ConnectionId);

    private async Task<WorkerLease> AcceptAsync(TaskAssignmentService service, Subtask job, WorkerConnection worker)
    {
        var grant = Present(await service.AcceptSubtaskAsync(job.Id, worker.ProviderId, worker.Id, _ct));
        Require(grant.ConnectionId == worker.ConnectionId && grant.Subtask.Status == SubtaskStatus.Assigned);
        Require(grant.Subtask.Task.Id == job.TaskId && grant.Subtask.Params == job.Params);
        return Lease(grant);
    }

    private SubmitResultDto Result(WorkerLease lease, double duration = 10, string device = "cpu",
        double memory = 16, object? outputs = null) => new()
    {
        SubtaskId = lease.SubtaskId, LeaseId = lease.LeaseId, CompletedAtUtc = database.Clock.GetUtcNow(),
        Metrics = new ExecutionMetricsDto { Device = device, DurationSeconds = duration, MemoryGBytes = memory },
        Outputs = outputs ?? new[] { new { tensorName = "token", payloadType = "Text", payload = "day" } }
    };

    private async Task RegistrationAsync()
    {
        await using var db = database.Open();
        var registry = database.Registry(db);
        Require(await registry.JoinAsync(Inactive, "a", "inactive", Hardware(), _ct) is null);
        Require(await registry.JoinAsync(Other, "a", "legacy", Hardware(protocol: 1), _ct) is null);
        Require(await registry.JoinAsync(Other, "a", "excess", Hardware(available: 17 * GiB), _ct) is null);
        Require(await registry.JoinAsync(Other, "a", "unknown", Hardware(execution: "magic"), _ct) is null);
        Require(await registry.JoinAsync(Other, "a", "invalid", Hardware(latency: double.NaN), _ct) is null);
        Require(await registry.JoinAsync(Other, "a", "invalid", Hardware(tops: double.PositiveInfinity), _ct) is null);
        foreach (var protocol in new[] { 2, 3, 4, 5, 7 })
            Require(await registry.JoinAsync(Other, "retired", "other", Hardware(protocol: protocol), _ct) == null);
        var first = await ConnectAsync(db, "shared");
        var current = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == first.Id, _ct);
        Require(current.IsConnected && !current.SupportsLanguage && current.ProtocolVersion == HardwareCapabilitiesDto.ProfileProtocol);
        var other = await ConnectAsync(db, "shared", Other);
        Advance(1);
        var latest = await ConnectAsync(db, "shared", hardware: Hardware(execution: "gpu"));
        Require(first.Id == latest.Id && first.Id != other.Id);
        Require(!await registry.DisconnectAsync(first, _ct));
        Require(!await registry.ReplaceCachedModelsAsync(first, [Model], _ct));
        var capacity = new AvailableCapacityDto(8 * GiB, GiB, 90 * GiB, 80, 16, 23);
        Require(!await registry.UpdateCapacityAsync(first, capacity, _ct));
        Require(!await registry.UpdateCapacityAsync(latest, capacity with { DownloadMbps = double.NaN }, _ct));
        Require(!await registry.UpdateCapacityAsync(latest, capacity with { RamBytes = 17 * GiB }, _ct));
        database.Sql.Reset();
        Require(await registry.UpdateCapacityAsync(latest, capacity, _ct));
        Require(database.Sql.Statements is [var statement] && SqlTrace.IsUpdate(statement));
        var refreshed = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == latest.Id, _ct);
        Require(refreshed.AvailableRamBytes == capacity.RamBytes && refreshed.AvailableVideoMemoryBytes == GiB &&
            refreshed.AvailableDiskBytes == capacity.DiskBytes && refreshed.NetworkMbps == 16 &&
            refreshed.NetworkLatencyMs == 23);
        Require(await registry.ReplaceCachedModelsAsync(latest,
            [Model, Model, "http://example.invalid", Model + "?sig=fake", "file:///test"], _ct));
        Require(await TestQueries.Cached(db, latest.Id, _ct) == 1);
        Require(await registry.ReplaceCachedModelsAsync(latest, [], _ct));
        Require(await TestQueries.Cached(db, latest.Id, _ct) == 0);
        Require(await registry.DisconnectAsync(latest, _ct));
        Require(!await registry.DisconnectAsync(latest, _ct));
        Require(await registry.DisconnectAsync(other, _ct));
        const long maximum = (long)int.MaxValue << 20;
        var large = Hardware(language: true) with
        {
            TotalRamBytes = 2048 * GiB, AvailableRamBytes = 2048 * GiB,
            LanguageMemoryBytes = 2048 * GiB, LanguageCacheBytes = maximum,
            Engines = Present(Hardware(language: true).Engines) with { Limits = new(2048 * GiB, 0, 128 * GiB, null) }
        };
        Require(await registry.JoinAsync(Other, "shared", "cache-overflow",
            large with { LanguageCacheBytes = maximum + 1 }, _ct) is null);
        Require(await registry.JoinAsync(Other, "shared", "memory-overflow",
            large with { LanguageMemoryBytes = maximum + 1 }, _ct) is null);
        var expanded = await ConnectAsync(db, "shared", Other, hardware: large);
        var registered = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == expanded.Id, _ct);
        Require(registered.LanguageMemoryBytes == large.LanguageMemoryBytes && registered.LanguageCacheBytes == maximum);
        Require(await registry.DisconnectAsync(expanded, _ct));
        Console.WriteLine("OK registration, active identity, protocol, budget representation, superseded sessions and cache.");
    }

    private async Task CompletionAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db);
        var worker = await ConnectAsync(db, "receipts");
        var job = await OneAsync(db);
        var requesterBefore = await TestQueries.Balance(db, Requester, _ct);
        var providerBefore = await TestQueries.Balance(db, Provider, _ct);
        Require(await service.AcceptSubtaskAsync(job.Id, Other, worker.Id, _ct) is null);

        database.Sql.Reset();
        var lease = await AcceptAsync(service, job, worker);
        var grantCommands = database.Sql.Statements.Length;
        var state = await TestQueries.State(db, job.Id, _ct);
        Require(state.LiveLeases == 1 && state.Leases == 1 && state.Activities == 1);
        Require(state.Provider == Provider && state.Device == worker.Id && state.Parent == TaskState.InProgress);
        Require(state.Due == Now.AddSeconds(_limits.LeaseSeconds));
        Require(await service.AcceptSubtaskAsync(job.Id, Provider, worker.Id, _ct) is null);

        Advance(1);
        var invalid = new[]
        {
            lease with { LeaseId = Guid.NewGuid() }, lease with { SubtaskId = Guid.NewGuid() },
            lease with { DeviceId = Guid.NewGuid() }, lease with { ProviderId = Other },
            lease with { ConnectionId = "wrong" }
        };
        foreach (var fake in invalid)
        {
            Require(await service.UpdateProgressAsync(fake, 40, _ct) is null);
            Require(await service.FailSubtaskAsync(fake, _ct) is null);
            Require(await service.CompleteSubtaskAsync(fake, Result(fake, 1), _ct) is null);
        }
        Require(await service.UpdateProgressAsync(lease, 101, _ct) is null);
        Require(await service.UpdateProgressAsync(lease, -1, _ct) is null);
        var first = Present(await service.UpdateProgressAsync(lease, 40, _ct));
        Require(first.Changed && first.Subtask.Status == SubtaskStatus.Executing);
        Advance(1);
        database.Sql.Reset();
        var renewed = Present(await service.UpdateProgressAsync(lease, 15, _ct));
        var renewCommands = database.Sql.Statements.Length;
        Require(!renewed.Changed && renewed.Subtask.Progress == 40);
        var progress = Present(await service.UpdateProgressAsync(lease, 100, _ct));
        Require(progress.Subtask.Progress == 99);
        var live = await TestQueries.State(db, job.Id, _ct);
        Require(live.Progress == 99 && live.Due == Now.AddSeconds(_limits.LeaseSeconds) && live.Activities == 3);
        var environment = Present(await service.UpdateEnvironmentAsync(lease,
            new ExecutionEnvironmentUpdate { OnnxModelReady = true, BackendType = "CPU" }, _ct));
        Require(environment.Changed);
        Advance(8);

        foreach (var result in new[]
        {
            Result(lease, 11), Result(lease, -1), Result(lease, double.NaN), Result(lease, device: "gpu"),
            Result(lease, device: "npu"), Result(lease, memory: -1), Result(lease, memory: 17),
            Result(lease, outputs: Array.Empty<string>()),
            Result(lease, outputs: new[] { new { tensorName = "wrong", payload = "x" } }),
            Result(lease, outputs: new[] { new { tensorName = "token", fileUrl = Model, format = "igt" } }),
            Result(lease, outputs: new[] { new { tensorName = "token", payload = new string('x', _limits.MaxResultBytes) } })
        }) Require(await service.CompleteSubtaskAsync(lease, result, _ct) is null);

        Require((await TestQueries.State(db, job.Id, _ct)) is { LiveLeases: 1, Earnings: 0, Debits: 0 });
        database.Sql.Reset();
        var receipt = Result(lease);
        var done = Present(await service.CompleteSubtaskAsync(lease, receipt, _ct));
        var completionCommands = database.Sql.Statements.Length;
        Require(done is { Replay: false, TaskCompleted: true, Siblings: 1 });
        Require(await service.CompleteSubtaskAsync(lease, receipt, _ct) is { Replay: true });
        Require(await service.CompleteSubtaskAsync(lease, Result(lease, 2), _ct) is null);
        Require(await service.UpdateProgressAsync(lease, 70, _ct) is null);
        Require(await service.FailSubtaskAsync(lease, _ct) is null);
        var final = await TestQueries.State(db, job.Id, _ct);
        Require(final is { Parent: TaskState.Completed, Status: SubtaskStatus.Completed, Progress: 100,
            Retry: false, Due: null, Activities: 5, LiveLeases: 0, Leases: 1, Earnings: 1, Debits: 1 });
        Require(final.Credit == 0.0026m && final.Debit == 0.00312m);
        Require(await TestQueries.Balance(db, Requester, _ct) == requesterBefore - final.Debit);
        Require(await TestQueries.Balance(db, Provider, _ct) == providerBefore + final.Credit);
        using var persisted = JsonDocument.Parse(Present(final.Result));
        Require(!persisted.RootElement.TryGetProperty("leaseId", out _));
        Require(persisted.RootElement.GetProperty("outputs")[0].GetProperty("payload").GetString() == "day");
        Console.WriteLine($"OK atomic single grant ({grantCommands} SQL), renewal ({renewCommands}), completion ({completionCommands}), exact legacy rates and replays.");
    }
}
