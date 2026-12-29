using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    public async Task DeviceProfilesAsync()
    {
        await SeedAsync();
        await ProfileTransportAsync();
        await ProfileEstimatesAsync();
        await DeviceIdentityAsync();
        await EngineProfilesAsync();
        await ProjectionOffersAsync();
    }

    private async Task DeviceIdentityAsync()
    {
        await using var db = database.Open();
        var registry = database.Registry(db);
        var phone = ProfiledHardware() with
        {
            NpuName = "Test NPU", NpuVerified = true,
            Engines = Present(ProfiledHardware().Engines) with { AcceleratorsAllowed = true }
        };
        var identity = JsonSerializer.SerializeToElement(Hardware(), JsonSerializerOptions.Web);
        Require(identity.GetProperty("deviceKind").GetString() == "desktop" &&
            identity.GetProperty("operatingSystem").GetString() == "windows");
        foreach (var invalid in new[]
        {
            phone with { PersonalOnly = true }, phone with { DeviceKind = null }, phone with { OperatingSystem = null },
            phone with { DeviceKind = (ClientDeviceKind)55 }, phone with { OperatingSystem = (DeviceOperatingSystem)66 },
            phone with { DeviceKind = ClientDeviceKind.Desktop }, phone with { OperatingSystem = DeviceOperatingSystem.Windows }
        })
            Require(await registry.JoinAsync(Other, "invalid", "invalid-device", invalid, _ct) == null);

        Require(!await registry.RememberDeviceAsync("missing", "android", DeviceOperatingSystem.Android, _ct));
        Require(await registry.RememberDeviceAsync(Other, "android", DeviceOperatingSystem.Android, _ct));
        Require(await registry.RememberDeviceAsync(Other, "android", DeviceOperatingSystem.Android, _ct));
        var roster = new ProviderDashboardHandler(db, database.Clock, database.Options);
        var offline = (await roster.DevicesAsync(Other, "android", null, _ct)).Items.Single(d => d.IsCurrent);
        Require(!offline.Connected && offline.DeviceKind == ClientDeviceKind.Phone && offline.CompletedLast24Hours == 0);

        var android = await ConnectAsync(db, "android", Other, phone);
        Require(android.Id == offline.Id);
        Require(await registry.RememberDeviceAsync(Other, "android", DeviceOperatingSystem.Android, _ct));
        var ios = await ConnectAsync(db, "ios", Other,
            phone with { OperatingSystem = DeviceOperatingSystem.Ios, PersonalOnly = false });
        var desktop = await ConnectAsync(db, "windows", Other, Hardware() with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows
        });
        var hidden = await ConnectAsync(db, "android", Requester);
        var sample = new AvailableCapacityDto(GiB, 0, GiB, 42, 18, 19)
        {
            Measurements = new() { MetricsVersion = 2, Timestamp = database.Clock.GetUtcNow(), CpuCores = 8, NpuName = "Test NPU" }
        };
        Require(await registry.UpdateCapacityAsync(android, sample, _ct));
        database.Sql.Reset();
        database.Sql.CaptureSelectTag = "Test.WorkerProfile";
        Require(Present(await ProfileFor(db, Other, "android", _ct)) is { Npu: false, Gpu: false });
        Require(database.Sql.Statements.Length == 1);
        await database.Sql.InspectPlanAsync("Registered hardware profile", db, _ct);
        Require(await registry.DisconnectAsync(ios, _ct));

        foreach (var size in new[] { 1, _limits.PageSize })
        {
            var dashboard = new ProviderDashboardHandler(db, database.Clock,
                Options.Create(new DispatchOptions { PageSize = size }));
            var rows = new List<ProviderDevice>();
            Guid? cursor = null;
            do
            {
                database.Sql.Reset();
                database.Sql.CaptureNextSelect = cursor == null;
                var page = await dashboard.DevicesAsync(Other, "android", cursor, _ct);
                var sql = database.Sql.Statements.Single();
                Require(sql.Contains("TOP(") && sql.Contains("ORDER BY") && sql.Contains("[ProviderUserId]") &&
                    sql.Contains("[IsActive]") && !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]"));
                if (cursor == null) await database.Sql.InspectPlanAsync("Device identities " + size, db, _ct);
                Require(page.Items.Count <= size && (page.Next == null || page.Next == page.Items[^1].Id));
                rows.AddRange(page.Items);
                cursor = page.Next;
            } while (cursor != null && rows.Count < 50);
            Require(cursor == null && rows.Select(d => d.Id).Distinct().Count() == rows.Count);
            Require(rows.All(d => d.Id != hidden.Id));
            var local = rows.Single(d => d.IsCurrent);
            Require(local.Id == android.Id && local is { Connected: true, PersonalOnly: false } &&
                local.Measurements == sample.Measurements with { NpuVerified = true });
            Require(rows.Single(d => d.Id == ios.Id) is { Connected: false, PersonalOnly: false });
            CheckDevice(local, "phone", "android");
            CheckDevice(rows.Single(d => d.Id == ios.Id), "phone", "ios");
            CheckDevice(rows.Single(d => d.Id == desktop.Id), "desktop", "windows");
        }
        foreach (var worker in new[] { android, desktop, hidden })
            Require(await registry.DisconnectAsync(worker, _ct));
        Console.WriteLine("OK owner-only mobile and desktop dashboard, capacity refresh, 1 SQL per page.");
    }

    private static HardwareCapabilitiesDto ProfiledHardware() =>
        Hardware(protocol: HardwareCapabilitiesDto.ProfileProtocol, language: true) with
        {
            DeviceKind = ClientDeviceKind.Phone, OperatingSystem = DeviceOperatingSystem.Android,
            Engines = new(WorkerEngineProfileDto.Revision) {
                UnifiedMemory = true, AcceleratorsAllowed = false, Limits = new(16 * GiB, 0, 128 * GiB, null)
            },
            KernelRuntime = null, TotalVideoMemoryBytes = 0, AvailableVideoMemoryBytes = 0
        };

    private static void CheckDevice(ProviderDevice row, string kind, string os)
    {
        var json = JsonSerializer.SerializeToElement(row, JsonSerializerOptions.Web);
        Require(json.GetProperty("deviceKind").GetString() == kind && json.GetProperty("operatingSystem").GetString() == os);
        Require(!json.TryGetProperty("hardwareCapabilitiesJson", out _) && !json.TryGetProperty("deviceIdentifier", out _));
    }

    private async Task EngineProfilesAsync()
    {
        await using var db = database.Open();
        var registry = database.Registry(db);
        var phone = ProfiledHardware();
        var profile = Present(phone.Engines);
        foreach (var invalid in new[]
        {
            phone with { ProtocolVersion = 5, Engines = null }, phone with { ProtocolVersion = 7 },
            phone with { Engines = null },
            phone with { Engines = profile with { Version = WorkerEngineProfileDto.Revision - 1 } },
            phone with { Engines = profile with { Version = WorkerEngineProfileDto.Revision + 1 } },
            phone with { DeviceKind = null, OperatingSystem = null },
            phone with { SupportsLanguage = false }, phone with { KernelRuntime = KernelRuntimeDto.Current },
            phone with { Engines = profile with { OnnxInference = true } },
            phone with { Engines = profile with { OnnxInference = true }, KernelRuntime = KernelRuntimeDto.Current },
            phone with { OperatingSystem = DeviceOperatingSystem.Ios,
                Engines = profile with { OnnxInference = true }, KernelRuntime = KernelRuntimeDto.Current },
            phone with { Engines = profile with { AcceleratorsAllowed = false }, NpuVerified = true, NpuName = "npu" },
            phone with { Engines = profile with { Limits = new(0, 0, GiB, null) } },
            phone with { Engines = profile with { Limits = new(GiB, 1, GiB, null) } },
            phone with { Engines = profile with { Limits = new(GiB, 0, GiB, double.NaN) } },
            phone with { AvailableDiskBytes = phone.TotalDiskBytes + 1 },
            phone with { Engines = profile with { OnnxTraining = true } },
            phone with { ExecutionProvider = "npu", NpuName = "unverified", NpuEstimatedTops = 25 },
            phone with { ExecutionProvider = "gpu", GpuName = "unverified", GpuEstimatedTops = 25 },
            phone with { SupportsPipelines = true, PipelineRuntime = "unsupported" },
            Hardware(protocol: 5) with { Engines = profile }
        })
            Require(await registry.JoinAsync(Other, "invalid", "invalid-profile", invalid, _ct) == null);

        var graph = phone with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
            SupportsLanguage = false, KernelRuntime = KernelRuntimeDto.Current,
            ExecutionProvider = "gpu", GpuName = "gpu", GpuEstimatedTops = 8, MaxConcurrentTasks = 3,
            TotalVideoMemoryBytes = 12 * GiB, AvailableVideoMemoryBytes = 10 * GiB,
            Engines = profile with
            {
                OnnxInference = true, GpuVerified = true, AcceleratorsAllowed = true,
                Limits = new(16 * GiB, 12 * GiB, 128 * GiB, null)
            }
        };
        Require(await registry.JoinAsync(Other, "unknown-consent", "missing-consent", graph with
        {
            Engines = Present(graph.Engines) with { AcceleratorsAllowed = null }
        }, _ct) == null);
        Require(await registry.JoinAsync(Other, "unverified-engine", "wrong-engine", phone with
        {
            NpuName = "npu", NpuVerified = true, ExecutionProvider = "npu",
            Engines = profile with { AcceleratorsAllowed = true }
        }, _ct) == null);
        var decoder = await ConnectAsync(db, "profile-decoder", Provider,
            phone with { GpuName = WorkerEngines.Onnx, NpuName = WorkerEngines.Lora });
        var pipeline = await ConnectAsync(db, "profile-pipeline", Provider,
            phone with { SupportsLanguage = false, SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime });
        var lora = await ConnectAsync(db, "profile-lora", Provider, phone with { Engines = profile with { LoraTraining = true } });
        var gpu = await ConnectAsync(db, "profile-gpu", Provider, graph);
        var trainer = await ConnectAsync(db, "profile-training", Provider,
            graph with { Engines = Present(graph.Engines) with { OnnxTraining = true } });
        var complete = await ConnectAsync(db, "profile-complete", Provider,
            Hardware(language: true));
        Guid[] ids = [decoder.Id, pipeline.Id, lora.Id, gpu.Id, trainer.Id, complete.Id];
        async Task AssertWorkers(TaskType type, bool cooperative, bool media, params Guid[] expected)
        {
            var job = Jobs(type: type);
            var work = job.Subtasks.Single();
            work.Cooperative = cooperative;
            work.Pipeline = media;
            if (cooperative) work.BatchGroupId = job.Id;
            db.Tasks.Add(job);
            await SaveAsync(db);
            database.Sql.Reset();
            database.Sql.CaptureNextSelect = true;
            var matches = await DispatchQueries.Candidates(db, ids, work.Id, "", Now, 128, 128, 8, null, false, null)
                .ToArrayAsync(_ct);
            Require(database.Sql.Statements.Length == 1 && matches.Select(m => m.DeviceId).ToHashSet().SetEquals(expected));
            await database.Sql.InspectPlanAsync($"Profiled {type} decoder={cooperative} pipeline={media}", db, _ct);
        }
        await AssertWorkers(TaskType.Inference, false, false, gpu.Id, trainer.Id, complete.Id);
        await AssertWorkers(TaskType.Train, false, false, trainer.Id, complete.Id);
        await AssertWorkers(TaskType.Inference, false, true, pipeline.Id);
        await AssertWorkers(TaskType.Inference, true, false, decoder.Id, lora.Id, complete.Id);
        await AssertWorkers(TaskType.Train, true, false, lora.Id, complete.Id);
        await CheckDecoderOffersAsync(db, phone, decoder, lora, complete);

        var request = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, Requester, RunTarget.Network, 0m, "");
        async Task<WorkerOffers.Offer[]> ReadPageAsync(Guid[] page)
        {
            database.Sql.Reset();
            database.Sql.CaptureSelectTag = "Dispatch.Offers";
            var rows = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, page).ToArrayAsync(_ct);
            var sql = database.Sql.Statements.Single();
            Require(sql.Contains("TOP(") && sql.Contains("RequiredComputeTops") &&
                sql.Contains("RequiredNetworkMbps") && !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]"));
            await database.Sql.InspectPlanAsync($"Offers page {page.Length}", db, _ct);
            return rows;
        }
        Require((await ReadPageAsync([gpu.Id])).Single().Id == gpu.Id);
        var offers = await ReadPageAsync([..ids, ..Enumerable.Range(ids.Length, WorkerOffers.PageSize - ids.Length).Select(_ => Guid.NewGuid())]);
        Require(offers.Select(o => o.Id).ToHashSet().SetEquals([gpu.Id, trainer.Id, complete.Id]));
        var offer = offers.Single(o => o.Id == gpu.Id);
        Require(offer is { UnifiedMemory: true, OnnxTraining: false });
        var budget = (long)(offer.Ram * .8m);
        var peak = Present(OnnxCompilerAdmission.Capacity(0, 0, true, false, offer, .8m)).MemoryBytes;
        Require(OnnxMemory.Committed(peak, true) + peak <= budget &&
            OnnxMemory.Committed(peak + 1, true) + peak + 1 > budget);

        var resource = Jobs(2);
        foreach (var work in resource.Subtasks)
        {
            work.RequiredRamBytes = 5 * GiB;
            work.RequiredVideoMemoryBytes = 3 * GiB;
            work.RequiresGpu = true;
            work.RequiredNetworkMbps = 15;
        }
        db.Tasks.Add(resource);
        await SaveAsync(db);
        var pairs = await DispatchQueries.Candidates(db, [gpu.Id], Guid.Empty, "", Now, 128, 128, 8, null, false, null)
            .ToArrayAsync(_ct);
        var stages = pairs.Where(c => c.TaskId == resource.Id).ToArray();
        Require(stages.Length == 2 && MatchPlanner.Select(stages, 2).Count == 1);
        var fractional = stages[0] with { Ram = 1, Video = 1, AvailableRam = 3, Safety = .8m };
        Require(MatchPlanner.Select([fractional], 1).Count == 0 &&
            MatchPlanner.Select([fractional with { AvailableRam = 4 }], 1).Count == 1);
        Require(MatchPlanner.Select(stages.Select(c => c with { UnifiedMemory = false }).ToArray(), 2).Count == 2);
        Require(MatchPlanner.Select(stages.Select(c => c with { Video = 0, RequiredMbps = 24 }).ToArray(), 2).Count == 1);
        var service = database.Service(db);
        var lease = await AcceptAsync(service, resource.Subtasks.First(), gpu);
        Require(await service.AcceptSubtaskAsync(resource.Subtasks.Last().Id, Provider, gpu.Id, _ct) == null);
        var remaining = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, [gpu.Id]).SingleAsync(_ct);
        Require(remaining.Ram == 6 * GiB && remaining.Network == 25);
        var demand = Jobs(2);
        foreach (var work in demand.Subtasks)
        {
            work.RequiresGpu = true;
            work.RequiredComputeTops = 5;
        }
        db.Tasks.Add(demand);
        await SaveAsync(db);
        var competing = await DispatchQueries.Candidates(db, [trainer.Id], Guid.Empty, "", Now, 128, 128, 8,
            null, false, null).Where(c => c.TaskId == demand.Id).ToArrayAsync(_ct);
        Require(competing.Length == 2 && MatchPlanner.Select(competing, 2).Count == 1);
        _ = await AcceptAsync(service, demand.Subtasks.First(), trainer);
        Require(await service.AcceptSubtaskAsync(demand.Subtasks.Last().Id, Provider, trainer.Id, _ct) == null);
        var spare = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, [trainer.Id]).SingleAsync(_ct);
        Require(spare.Tops == 3 && OnnxCompilerAdmission.Capacity(4, 0, true, false, spare, .8m) == null);
        var accelerator = graph with
        {
            ExecutionProvider = "npu", NpuName = "quantized", NpuVerified = true, NpuEstimatedTops = null,
            TotalVideoMemoryBytes = 0, AvailableVideoMemoryBytes = 0,
            Engines = profile with { OnnxInference = true, AcceleratorsAllowed = true }
        };
        var npu = await ConnectAsync(db, "profile-npu", Provider, accelerator);
        var cpu = await ConnectAsync(db, "profile-cpu", Provider, accelerator with
        {
            ExecutionProvider = "cpu", NpuVerified = false, NpuEstimatedTops = 20,
            Engines = Present(accelerator.Engines) with { AcceleratorsAllowed = false }
        });
        async Task AssertPlacementAsync(bool requiresGpu, bool requiresNpu, double tops, params Guid[] expected)
        {
            var task = Jobs();
            var job = task.Subtasks.Single();
            job.RequiresGpu = requiresGpu;
            job.RequiresNpu = requiresNpu;
            job.RequiredComputeTops = tops;
            db.Tasks.Add(task);
            await SaveAsync(db);
            var choices = await DispatchQueries.Candidates(db, [cpu.Id, npu.Id, trainer.Id], job.Id, "", Now,
                64, 64, 8, null, false, null).ToArrayAsync(_ct);
            Require(choices.Select(c => c.DeviceId).ToHashSet().SetEquals(expected));
        }
        await AssertPlacementAsync(false, false, 0, cpu.Id, npu.Id, trainer.Id);
        await AssertPlacementAsync(true, false, 0, trainer.Id);
        await AssertPlacementAsync(false, true, 0, npu.Id);
        await AssertPlacementAsync(false, true, .1);
        var unauthorized = Present(cpu.Capabilities);
        var withdrawn = await ConnectAsync(db, "profile-gpu", Provider, unauthorized);
        Require(withdrawn.Id == gpu.Id && await service.UpdateProgressAsync(lease with
            { ConnectionId = withdrawn.ConnectionId }, 10, _ct) == null);
        var restored = await ConnectAsync(db, "profile-gpu", Provider, graph);
        Require(restored.Id == gpu.Id && await service.UpdateProgressAsync(lease with
            { ConnectionId = restored.ConnectionId }, 10, _ct) != null);
        var replacement = await ConnectAsync(db, "profile-gpu", Provider, phone);
        Require(replacement.Id == gpu.Id && await service.UpdateProgressAsync(lease with
            { ConnectionId = replacement.ConnectionId }, 10, _ct) == null);
        await CheckCapacityWithdrawalAsync(db, unauthorized, accelerator);
        Console.WriteLine("OK independent V6 engines, V4/V5 refused, unified memory, bandwidth, consent and lease revocation.");
    }

    private async Task CheckDecoderOffersAsync(AppDbContext db, HardwareCapabilitiesDto phone,
        WorkerConnection decoder, WorkerConnection lora, WorkerConnection complete)
    {
        var own = await ConnectAsync(db, "profile-own", Requester, phone);
        var hidden = await ConnectAsync(db, "profile-private", Other, Present(lora.Capabilities) with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows, PersonalOnly = true
        });
        WorkerConnection[] active = [decoder, lora, complete, own, hidden];
        foreach (var worker in active) LiveWorkers.Register(worker);
        try
        {
            var language = new LanguageStore(db, database.Clock);
            const string model = "local/decoder";
            var revision = new string('b', 40);
            var root = LanguageStageDto.CacheRoot(model, revision);
            var layer = LanguageStageDto.CacheKey(model, revision, 0, 2);
            var slice = LanguageStageDto.TensorKey(model, revision, true, 0, 1, 0, 16);
            var registry = database.Registry(db);
            foreach (var (latest, older) in new[] { (slice, layer), (layer, slice), (slice, layer) })
            {
                Require(await registry.ReplaceCachedModelsAsync(complete, [latest, latest, older], _ct));
                database.Sql.Reset();
                var offers = await language.CandidatesAsync(Requester, root, 12, 10, _ct, target: RunTarget.Mixed);
                var cache = offers.Single(item => item.Id == complete.Id);
                Require(database.Sql.Statements.Length == 1 && cache.Cached == latest);
                var hint = cache.ToOffer(root, 2);
                Require((hint.CachedTensor != null) == (latest == slice) && (hint.CachedRange != null) == (latest == layer));
            }
            Console.WriteLine("OK Mixed most recent tensor or layer hint survives duplicate inventory and one SQL snapshot.");
            foreach (var target in new[] { RunTarget.Personal, RunTarget.Network, RunTarget.Mixed })
            foreach (bool training in new[] { false, true })
            {
                var allowed = new HashSet<Guid>();
                if (target != RunTarget.Network && !training) allowed.Add(own.Id);
                if (target != RunTarget.Personal)
                {
                    if (!training) allowed.Add(decoder.Id);
                    allowed.Add(lora.Id);
                    allowed.Add(complete.Id);
                }
                database.Sql.Reset();
                var options = await language.CandidatesAsync(Requester, "test/", 12, 10, _ct, target: target, training: training);
                Require(database.Sql.Statements.Length == 1 && options.Select(p => p.Id).ToHashSet().SetEquals(allowed));
            }
        }
        finally
        {
            foreach (var worker in active) LiveWorkers.Remove(worker);
        }
        Console.WriteLine("OK decoder and LoRA planning, private offers and all three destinations, one SELECT each.");
    }

    private async Task CheckCapacityWithdrawalAsync(AppDbContext db, HardwareCapabilitiesDto cpu, HardwareCapabilitiesDto npu)
    {
        var registry = database.Registry(db);
        var service = database.Service(db);
        const string name = "profile-refresh";
        var worker = await ConnectAsync(db, name, Provider, npu with { NetworkUploadMbps = null });
        var work = Jobs().Subtasks.Single();
        work.RequiresNpu = true;
        work.RequiredNetworkMbps = 8;
        db.Tasks.Add(work.Task);
        await SaveAsync(db);
        Require(Present(await ProfileFor(db, Provider, name, _ct)).Network == null);
        Require(await service.AcceptSubtaskAsync(work.Id, Provider, worker.Id, _ct) == null);
        var partial = new AvailableCapacityDto(8 * GiB, 0, 8 * GiB, null, 10, 4);
        Require(await registry.UpdateCapacityAsync(worker, partial, _ct));
        Require(Present(await ProfileFor(db, Provider, name, _ct)).Network == null);
        Require(await service.AcceptSubtaskAsync(work.Id, Provider, worker.Id, _ct) == null);
        database.Sql.Reset();
        database.Sql.CaptureNextSelect = true;
        Require(!await HasAnyGrant(db, work.Id, _ct));
        Require(database.Sql.Statements.Length == 1);
        await database.Sql.InspectPlanAsync("Unleased work", db, _ct);
        Require(await registry.UpdateCapacityAsync(worker, partial with { DownloadMbps = 20 }, _ct));
        var lease = await AcceptAsync(service, work, worker);
        var replacement = await ConnectAsync(db, name, Provider, cpu);
        Require(await service.UpdateProgressAsync(lease with { ConnectionId = replacement.ConnectionId }, 10, _ct) == null);
        Require(!await registry.UpdateCapacityAsync(worker, partial with { DownloadMbps = 20 }, _ct));
    }
}
