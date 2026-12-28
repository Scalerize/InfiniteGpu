using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using TypedSignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record RegisteredProfile(int Version, bool Personal, bool Gpu, bool Npu, long Ram,
        long Video, long Disk, double? Network);

    private static readonly Func<AppDbContext, string, string, CancellationToken, Task<RegisteredProfile?>> ProfileFor =
        EF.CompileAsyncQuery((AppDbContext context, string owner, string identifier, CancellationToken ct) =>
            context.Devices.TagWith("Test.WorkerProfile")
                .Where(d => d.ProviderUserId == owner && d.DeviceIdentifier == identifier && d.IsConnected)
                .Select(d => new RegisteredProfile(d.ProtocolVersion, d.PersonalOnly, d.HasGpu, d.HasNpu, d.AvailableRamBytes,
                    d.AvailableVideoMemoryBytes, d.AvailableDiskBytes, d.NetworkMbps))
                .SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<bool>> HasAnyGrant =
        EF.CompileAsyncQuery((AppDbContext context, Guid job, CancellationToken ct) =>
            context.ExecutionLeases.Any(l => l.SubtaskId == job));

    private async Task ProfileTransportAsync()
    {
        await using var db = database.Open();
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, database.Settings, _ct,
            services => services.AddSingleton<TimeProvider>(database.Clock));
        var phone = ProfiledHardware();
        var limits = new WorkerResourceLimitsDto(4 * GiB, 0, 2 * GiB, 14);
        phone = phone with
        {
            Engines = Present(phone.Engines) with { AcceleratorsAllowed = false, Limits = limits },
            GpuName = "unverified", GpuEstimatedTops = 500, NpuName = "unverified", NpuEstimatedTops = 100
        };
        const string identifier = "typed-profile-session";
        await using var connection = CreateClient(app.BaseAddress, Provider, identifier);
        await connection.StartAsync(_ct);
        var hub = connection.CreateHubProxy<ITaskHub>(_ct);
        foreach (var protocol in new[] { 4, 5, 7 })
        {
            var invalid = Hardware(protocol: protocol);
            await ThrowsAsync<ArgumentException>(() => hub.RegisterWorkerAsync(invalid));
            await ThrowsAsync<HubException>(() => hub.JoinProfiledTasks(invalid));
        }
        await ThrowsAsync<ArgumentException>(() => hub.RegisterWorkerAsync(phone with { Engines = null }));
        await ThrowsAsync<HubException>(() => hub.PausePublicSharing());
        await ThrowsAsync<HubException>(() => hub.JoinProfiledTasks(phone with { Engines = new(2) }));
        await ThrowsAsync<HubException>(() => hub.JoinProfiledTasks(phone with
        {
            Engines = new(1) { OnnxInference = true }, KernelRuntime = KernelRuntimeDto.Current
        }));
        Require(await ProfileFor(db, Provider, identifier, _ct) == null);
        await hub.RegisterWorkerAsync(phone);
        var registered = new RegisteredProfile(6, false, false, false, limits.RamBytes, 0, limits.DiskBytes, 14);
        Require(await ProfileFor(db, Provider, identifier, _ct) == registered);
        await hub.ReportCapacity(new(12 * GiB, 0, 10 * GiB, 50, 80, 10));
        Require(await ProfileFor(db, Provider, identifier, _ct) == registered);
        var task = Jobs();
        db.Tasks.Add(task);
        await SaveAsync(db);
        var work = task.Subtasks.Single().Id;
        await ThrowsAsync<HubException>(() => hub.AcceptSubtask(work));
        Require(!await HasAnyGrant(db, work, _ct));
        await ThrowsAsync<HubException>(() => hub.PausePublicSharing());
        await ThrowsAsync<HubException>(() => hub.JoinProfiledTasks(phone with { PersonalOnly = true }));
        Require(await ProfileFor(db, Provider, identifier, _ct) == registered);
        await hub.JoinProfiledTasks(Hardware() with { PersonalOnly = true });
        Require(await ProfileFor(db, Provider, identifier, _ct) is { Version: 6, Personal: true });
        Require(await database.Service(db).CancelTaskAsync(task.Id, Requester, _ct));
        await connection.StopAsync(_ct);
        await DesktopRenewalAsync(db, app.BaseAddress);
        Console.WriteLine("OK typed V6 SignalR registration, V4/V5 refused, owner limits and rejection before lease.");
    }

    private async Task ProfileEstimatesAsync()
    {
        using var fixture = new RegionBlobHeaders();
        using var transport = new HttpClientTransport(fixture);
        var local = new BlobServiceClient("UseDevelopmentStorage=true", new BlobClientOptions { Transport = transport });
        var host = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        using var storage = new TaskArtifactStorage(local, Options.Create(new AzureStorageOptions()), host.Environment);
        var estimator = new TaskResourceEstimator(storage);
        var task = NewRegion();
        Task<TaskResourceRequirementsDto> Estimate(TaskResourceRequirementsDto request, TaskType type = TaskType.Inference) =>
            estimator.EstimateAsync(Requester, type, [task.ModelUrl, task.Inference!.Bindings.Single().FileUrl], request, _ct);
        var auto = await Estimate(new());
        Require(auto.SourceBytes == 96 && auto.InputBytes == 32 && auto.WorkloadRamBytes > 0 &&
            auto.RamBytes >= auto.WorkloadRamBytes && auto.KernelProfile == null);
        var minimum = await Estimate(new()
        {
            RamBytes = 2 * GiB, DiskBytes = 2 * GiB, MinimumComputeTops = 1.5, MinimumNetworkMbps = 10,
            KernelProfile = KernelRuntimeDto.Current.Profile
        });
        Require(minimum.RamBytes >= 2 * GiB && minimum.DiskBytes >= 2 * GiB &&
            minimum.MinimumComputeTops == 1.5 && minimum.MinimumNetworkMbps == 10 &&
            minimum.KernelProfile == KernelRuntimeDto.Current.Profile && minimum.WorkloadRamBytes == auto.WorkloadRamBytes);
        foreach (var removed in new[] { "requiresGpu", "requiresNpu", "videoMemoryBytes", "automatic" })
            await ThrowsAsync<JsonException>(() =>
            {
                var payload = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    [removed] = removed == "videoMemoryBytes" ? GiB : true
                });
                JsonSerializer.Deserialize<TaskResourceRequirementsDto>(payload, JsonSerializerOptions.Web);
                return Task.CompletedTask;
            });
        await ThrowsAsync<ArgumentException>(() => Estimate(new() { MinimumComputeTops = double.PositiveInfinity }));
        await ThrowsAsync<ArgumentException>(() => Estimate(new() { MinimumNetworkMbps = double.NaN }));
        await ThrowsAsync<ArgumentException>(() => Estimate(new() { KernelProfile = KernelRuntimeDto.Current.Profile }, TaskType.Train));
        Console.WriteLine("OK Measured files, resource minima and graph profile, manual device and non-finite requirements rejected.");
    }
}
