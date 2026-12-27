using System.Text.Json;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    public async Task DeviceProfilesAsync()
    {
        await SeedAsync();
        await DeviceIdentityAsync();
        await EngineProfilesAsync();
    }

    private async Task DeviceIdentityAsync()
    {
        await using var db = database.Open();
        var registry = database.Registry(db);
        var phone = ProfiledHardware() with
        {
            NpuName = "Test NPU", NpuVerified = true,
            PersonalOnly = true
        };
        var legacy = JsonSerializer.SerializeToElement(Hardware(), JsonSerializerOptions.Web);
        Require(!legacy.TryGetProperty("deviceKind", out _) && !legacy.TryGetProperty("operatingSystem", out _));
        foreach (var invalid in new[]
        {
            phone with { DeviceKind = null }, phone with { OperatingSystem = null },
            phone with { DeviceKind = (ClientDeviceKind)55 }, phone with { OperatingSystem = (DeviceOperatingSystem)66 },
            phone with { DeviceKind = ClientDeviceKind.Desktop }, phone with { OperatingSystem = DeviceOperatingSystem.Windows }
        })
            Require(await registry.JoinAsync(Other, "invalid", "invalid-device", invalid, _ct) == null);

        var android = await ConnectAsync(db, "android", Other, phone);
        var ios = await ConnectAsync(db, "ios", Other,
            phone with { OperatingSystem = DeviceOperatingSystem.Ios, PersonalOnly = false });
        var desktop = await ConnectAsync(db, "windows", Other, Hardware() with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows
        });
        var old = await ConnectAsync(db, "old-client", Other);
        var hidden = await ConnectAsync(db, "android", Requester);
        var sample = new AvailableCapacityDto(GiB, 0, GiB, 42, 18, 19)
        {
            Measurements = new() { MetricsVersion = 2, Timestamp = database.Clock.GetUtcNow(), CpuCores = 8, NpuName = "Test NPU" }
        };
        Require(await registry.UpdateCapacityAsync(android, sample, _ct));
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
            Require(local.Id == android.Id && local is { Connected: false, PersonalOnly: true } &&
                local.Measurements == sample.Measurements with { NpuVerified = true });
            Require(rows.Single(d => d.Id == ios.Id) is { Connected: false, PersonalOnly: false });
            CheckDevice(local, "phone", "android");
            CheckDevice(rows.Single(d => d.Id == ios.Id), "phone", "ios");
            CheckDevice(rows.Single(d => d.Id == old.Id), "desktop", "windows");
            CheckDevice(rows.Single(d => d.Id == desktop.Id), "desktop", "windows");
        }
        foreach (var worker in new[] { android, desktop, old, hidden })
            Require(await registry.DisconnectAsync(worker, _ct));
        Console.WriteLine("OK owner-only mobile and desktop dashboard, legacy client, capacity refresh, 1 SQL per page.");
    }

    private static HardwareCapabilitiesDto ProfiledHardware() =>
        Hardware(protocol: HardwareCapabilitiesDto.ProfileProtocol, language: true) with
        {
            DeviceKind = ClientDeviceKind.Phone, OperatingSystem = DeviceOperatingSystem.Android,
            Engines = new(WorkerEngineProfileDto.Revision) { UnifiedMemory = true },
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
            phone with { Engines = null }, phone with { Engines = profile with { Version = 2 } },
            phone with { DeviceKind = null, OperatingSystem = null },
            phone with { SupportsLanguage = false }, phone with { KernelRuntime = KernelRuntimeDto.Current },
            phone with { Engines = profile with { OnnxInference = true } },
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
            Engines = profile with { OnnxInference = true, GpuVerified = true }
        };
        var decoder = await ConnectAsync(db, "profile-decoder", Provider,
            phone with { GpuName = WorkerEngines.Onnx, NpuName = WorkerEngines.Lora });
        var pipeline = await ConnectAsync(db, "profile-pipeline", Provider,
            phone with { SupportsLanguage = false, SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime });
        var lora = await ConnectAsync(db, "profile-lora", Provider, phone with { Engines = profile with { LoraTraining = true } });
        var gpu = await ConnectAsync(db, "profile-gpu", Provider, graph);
        var trainer = await ConnectAsync(db, "profile-training", Provider,
            graph with { Engines = Present(graph.Engines) with { OnnxTraining = true } });
        var legacy = await ConnectAsync(db, "profile-legacy", Provider,
            Hardware(protocol: HardwareCapabilitiesDto.KernelProtocol, language: true));
        Guid[] ids = [decoder.Id, pipeline.Id, lora.Id, gpu.Id, trainer.Id, legacy.Id];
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
        await AssertWorkers(TaskType.Inference, false, false, gpu.Id, trainer.Id, legacy.Id);
        await AssertWorkers(TaskType.Train, false, false, trainer.Id, legacy.Id);
        await AssertWorkers(TaskType.Inference, false, true, pipeline.Id);
        await AssertWorkers(TaskType.Inference, true, false, decoder.Id, lora.Id, legacy.Id);
        await AssertWorkers(TaskType.Train, true, false, lora.Id, legacy.Id);

        var request = new WorkerOffers.Request(WorkerOffers.Engine.Onnx, Requester, RunTarget.Network, 0m, "");
        var offers = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, ids).ToArrayAsync(_ct);
        Require(offers.Select(o => o.Id).ToHashSet().SetEquals([gpu.Id, trainer.Id, legacy.Id]));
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
        Require(MatchPlanner.Select(stages.Select(c => c with { UnifiedMemory = false }).ToArray(), 2).Count == 2);
        Require(MatchPlanner.Select(stages.Select(c => c with { Video = 0, RequiredMbps = 24 }).ToArray(), 2).Count == 1);
        var service = database.Service(db);
        var lease = await AcceptAsync(service, resource.Subtasks.First(), gpu);
        Require(await service.AcceptSubtaskAsync(resource.Subtasks.Last().Id, Provider, gpu.Id, _ct) == null);
        var remaining = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, [gpu.Id]).SingleAsync(_ct);
        Require(remaining.Ram == 6 * GiB && remaining.Network == 25);
        var replacement = await ConnectAsync(db, "profile-gpu", Provider, phone);
        Require(replacement.Id == gpu.Id && await service.UpdateProgressAsync(lease with
            { ConnectionId = replacement.ConnectionId }, 10, _ct) == null);
        Console.WriteLine("OK independent V6 engines, V5 compatibility, unified memory, bandwidth and lease downgrade.");
    }
}
