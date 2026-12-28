using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Actual server DTOs and SignalR JSON on a loopback socket. Artifact requests stay inside TestStore.
public sealed class PhoneTestHub(PhoneTestState fixture) : Hub
{
    public async Task JoinProfiledTasks(HardwareCapabilitiesDto offer)
    {
        fixture.Connection ??= Context.ConnectionId;
        if (Context.ConnectionId != fixture.Connection) throw new Exception("Unexpected second provider connection.");
        fixture.InitialOffer ??= offer;
        fixture.Offer = offer;
        Interlocked.Increment(ref fixture.Registrations);
        await Clients.Caller.SendAsync("OnExecutionRequested", fixture.Request);
        await Clients.Caller.SendAsync("OnExecutionRequested", fixture.Request);
    }

    public void ReportLeaseProgress(Guid id, Guid lease, int percent)
    {
        if (lease == fixture.ExpiredLease) throw new HubException("Lease expired.");
        if (id == fixture.Request.Subtask.Id && lease == fixture.Request.LeaseId && percent == 5)
            fixture.Confirmed = true;
    }

    public void ReportCapacity(AvailableCapacityDto _) { }
    public void SubmitResult(SubmitResultDto result) => fixture.Result.TrySetResult(result);
    public void FailedResult(FailedResultDto _) => fixture.Result.TrySetException(new Exception("Unexpected failure."));
}

public sealed class PhoneTestState
{
    public readonly Dictionary<string, byte[]> Files = new();
    public ExecutionRequestedDto Request;
    public Guid? ExpiredLease;
    public int Downloads;
    public readonly TaskCompletionSource<SubmitResultDto> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HardwareCapabilitiesDto? Offer, InitialOffer;
    public string? Connection;
    public TaskCompletionSource? DownloadStarted;
    public TaskCompletionSource? ContinueDownload;
    public bool Confirmed;
    public int Registrations;
    public int Uploads;
    public byte[]? Uploaded;
    public readonly byte[] Expected;
    public string Receipt => ArtifactReference.Create(Request.Subtask.TaskId, Request.Subtask.Id,
        TaskUploadFileType.Output, "t2", "npy");
    public string Storage = "storage.unit.test";

    public PhoneTestState(AutomaticOnnxDto? acceleration = null, Guid? sourceSubtaskId = null, bool typed = false,
        RegionPhase phase = RegionPhase.Inference, bool[]? mask = null)
    {
        var task = Guid.NewGuid();
        var job = Guid.NewGuid();
        var source = sourceSubtaskId ?? job;
        var scope = Guid.NewGuid();
        InfiniteGPU.Runtime.TensorRegion region = mask != null
            ? new([new(ScalarType.Float32, [4]), new(ScalarType.Bool, [4])],
                [new(new DataSelection(OperationKind.Compress), [0, 1])], [2], 4096) { Phase = phase }
            : typed
            ? new([new(ScalarType.Float32, [2]), new(ScalarType.Int64, [2])],
                [new(new SpecialArithmetic(OperationKind.Ldexp), [0, 1])], [2], 4096) { Phase = phase }
            : new([new(ScalarType.Float32, [1, 1, 3, 3]), new(ScalarType.Float32, [1, 1, 2, 2])],
                [new(new Convolution(2, 1, false, [], [], []), [0, 1])], [2], 4096) { Phase = phase };
        byte[] File(int slot, params float[] values) =>
            [.. PortableRegionGraph.Header(region.Values[slot]), .. MemoryMarshal.AsBytes(values.AsSpan())];
        string Input(string name) => ArtifactReference.Create(task, source, TaskUploadFileType.Input, name, "npy");
        string model = ArtifactReference.Create(task, source, TaskUploadFileType.Model, "model", "onnx");
        Files[model] = PortableRegionGraph.Compile(region, default);
        Files[Input("t0")] = typed ? File(0, 1.5f, -2f) : File(0, 1, 2, 3, 4, 5, 6, 7, 8, 9);
        Files[Input("t1")] = typed
            ? [.. PortableRegionGraph.Header(region.Values[1]), .. BitConverter.GetBytes(3L), .. BitConverter.GetBytes(-1L)]
            : File(1, -1, -1, 1, 0);
        string Digest(string key) => RegionSourceDigests.Compute(scope, Files[key]);
        Expected = typed ? File(2, 12f, -1f) : File(2, 1, 0, -2, -3);
        if (mask != null)
        {
            float[] values = [1, 2, 3, 4];
            Files[Input("t0")] = File(0, values);
            Files[Input("t1")] = [.. PortableRegionGraph.Header(region.Values[1]), .. mask.Select(Convert.ToByte)];
            float[] retained = values.Where((_, i) => mask[i]).ToArray();
            Expected = [.. PortableRegionGraph.Header(region.Values[2], [retained.Length]),
                .. MemoryMarshal.AsBytes(retained.AsSpan())];
        }
        Request = new()
        {
            LeaseId = Guid.NewGuid(), ProviderUserId = "owner", Personal = false,
            RequestedAtUtc = DateTime.UtcNow, GraphBytes = 32 << 20,
            Subtask = new()
            {
                Id = job, TaskId = task, TaskType = TaskType.Inference, AssignedProviderId = "owner",
                ExecutionState = acceleration == null ? null : new() { AutomaticOnnx = acceleration },
                ExecutionSpec = new()
                {
                    PortableProfile = WorkerEngineProfileDto.PortableRegionProfile, OnnxModelUrl = model,
                    RegionPhase = phase == RegionPhase.Inference ? null : phase.ToString().ToLowerInvariant(),
                    RegionReuse = new(scope, DateTimeOffset.UtcNow.AddMinutes(2),
                        new(Digest(model), [Digest(Input("t0")), Digest(Input("t1"))]), Files[model].Length,
                        Files[Input("t0")].Length + Files[Input("t1")].Length, source),
                    ExpectedModelSha256 = Convert.ToHexString(SHA256.HashData(Files[model]))
                },
                ResourceRequirements = new() { RamBytes = 512 << 20, DiskBytes = 256 << 20 },
                ParametersJson = JsonSerializer.Serialize(new
                {
                    inference = new
                    {
                        bindings = new[] { "t0", "t1" }.Select(tensorName =>
                            new { tensorName, payloadType = "Binary", fileUrl = Input(tensorName) }),
                        outputs = new[] { new { tensorName = "t2", payloadType = "Binary", fileFormat = "npy" } }
                    }
                })
            }
        };
    }
}

internal static partial class PhoneProviderTests
{
    private static readonly ShareSettings Preferences = new(1, 1, 1, false, false, 0, 2);
    private const long GiB = 1L << 30;
    private static readonly PhoneResources Resources = new(8 * GiB, 4 * GiB, GiB, 64 * GiB, 40 * GiB, 8,
        90, true, false, true, true, true, false, SharingAllowed: true, Idle: true)
        { DirectPath = PhoneDirectPath.WithLocalAccess };

    internal static async Task RunAsync()
    {
        Check(await PhoneProvider.IsAvailableAsync(default));
        PortableRegionTests.Run();
        CheckLongConnection();
        await PhoneTicketTests.RunAsync();
        var proof = await InfiniteGPU.Mobile.Isolated.RegionProof.RunAsync(default);
        Console.WriteLine($"PASS isolated phone lease, {proof.Device}, {proof.GraphBytes} B graph, {proof.OutputBytes} B NPY, SHA-256 {proof.Sha256}.");
        Check(PhoneProvider.StorageHost(new("https://client.infinitegpu.test")) == "storage.client.infinitegpu.test");
        var fixture = new PhoneTestState
        {
            DownloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueDownload = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        CheckRestrictions(fixture);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(fixture);
        await using var app = builder.Build();
        app.MapHub<PhoneTestHub>("/taskhub");
        bool? sharing = null;
        app.MapGet("/api/auth/session", () => sharing.HasValue
            ? Results.Json(new { account = "owner", phoneSharingEnabled = sharing.Value })
            : Results.Json(new { account = "owner" }));
        await app.StartAsync();
        var api = new Uri(app.Urls.Single());
        using (var verifier = new SessionVerifier(api, allowLoopbackDevelopment: true))
        {
            Check(await verifier.AccountAsync("test-token", default) == "owner");
            Check(verifier.LastVerified is { PhoneSharingEnabled: false });
            sharing = true;
            Check((await verifier.VerifyAsync("test-token", default))?.PhoneSharingEnabled == true);
            sharing = false;
            Check((await verifier.VerifyAsync("test-token", default))?.PhoneSharingEnabled == false);
        }
        await RecoveryAsync();
        await CheckDirectPermissionAsync();
        await CheckAcceleratedLeaseAsync(api);
        await CheckTypedLeaseAsync(api);
        await CheckPhasesAsync(api);
        await CheckVariableOutputsAsync(api);
        var policy = new TestPolicy();
        await CheckKernelGateAsync(api, fixture);
        using var lifetime = new CancellationTokenSource();
        HttpClient Client() => new(new TestStore(fixture)) { BaseAddress = api };
        var worker = new RegionWorker(api, "storage.unit.test", "owner", "phone", "test-token", policy.Sample,
            new TestKernelHost(), Client, TimeSpan.FromMilliseconds(100));
        await using var provider = new PhoneProvider(policy, worker, lifetime.Token);
        var request = new ShareRequest(true, provider.Status().Generation, Preferences);
        Check(provider.Status() is { FirstSetup: true, Enabled: false, Connected: false });
        var initial = provider.Read();
        Check(initial.GetProperty("direct").GetBoolean() && initial.GetProperty("accelerators").GetBoolean());
        Check(!initial.TryGetProperty("supportsAccelerators", out _) && !initial.TryGetProperty("supportsDirect", out _));
        Check(!initial.TryGetProperty("supportsPersonal", out _) && !initial.TryGetProperty("personalOnly", out _));
        var serialized = JsonSerializer.Serialize(Preferences, BridgeJson.Default.ShareSettings);
        Check(!serialized.Contains("personalOnly", StringComparison.Ordinal));
        var legacy = serialized[..^1] + ",\"personalOnly\":true}";
        Throws<JsonException>(() => JsonSerializer.Deserialize(legacy, BridgeJson.Default.ShareSettings));
        await Reject<BridgeException>(() => provider.ChangeAsync(request, default));
        Check(fixture.Registrations == 0 && !provider.Status().Enabled && policy.Saved == null);
        policy.ServiceAvailable = true;
        policy.ResourcesNow = Resources with { SharingAllowed = false };
        await Reject<BridgeException>(() => provider.ChangeAsync(request, default));
        Check(!provider.Read().GetProperty("sharingAllowed").GetBoolean() && fixture.Registrations == 0);
        Check(policy.DirectChanges.Count == 0);
        policy.ResourcesNow = Resources;
        await provider.ChangeAsync(request, default);
        await Reject<BridgeException>(() => provider.ChangeAsync(request, default));
        await fixture.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Check(provider.Status() is { FirstSetup: false, Direct: false, Accelerators: false });
        var broader = Preferences with { Direct = true, Accelerators = true };
        await provider.ChangeAsync(new(true, provider.Status().Generation, broader), default);
        Check(policy.DirectChanges is [false, true]);
        await Task.Delay(350);
        Check(fixture.Registrations == 1 && provider.Status().Connected && fixture.Uploads == 0);
        fixture.ContinueDownload.TrySetResult();
        var result = await fixture.Result.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Check(fixture.InitialOffer is
        {
            DeviceKind: ClientDeviceKind.Phone, OperatingSystem: DeviceOperatingSystem.Android,
            LogicalRegionPhases: true,
            ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol, ExecutionProvider: "cpu", PersonalOnly: false,
            Engines: { PortableRegions: true, AcceleratorsAllowed: false, GpuVerified: false, OnnxInference: false },
            AvailableRamBytes: GiB, CpuCoreCount: 1
        });
        Check(fixture.Confirmed && fixture.Uploads == 1);
        Check(provider.Status() is { FirstSetup: false, Direct: true, Accelerators: true });
        Check(fixture.Uploaded != null && fixture.Uploaded.AsSpan().SequenceEqual(fixture.Expected));
        Check(result.SubtaskId == fixture.Request.Subtask.Id && result.LeaseId == fixture.Request.LeaseId &&
            result.Metrics is { Device: "cpu", WorkingBytes: 68, AcceleratorBytes: 0 });
        var output = ((JsonElement)result.Outputs!)[0];
        Check(output.GetProperty("fileUrl").GetString() == fixture.Receipt &&
            output.GetProperty("sha256").GetString() == Convert.ToHexStringLower(SHA256.HashData(fixture.Expected)) &&
            output.GetProperty("tensorName").GetString() == "t2");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (provider.Status().CompletedLastHour != 1) await Task.Delay(20, timeout.Token);
        Check(provider.Status().Connected);
        if (PhoneDirect.Available) await WaitUntilAsync(() => fixture.Offer?.DirectRegions == true);
        int before = fixture.Registrations;
        policy.ResourcesNow = Resources with
        {
            Calibration = new DeviceMeasurementsDto
            {
                MetricsVersion = 2, CalibratedAt = DateTimeOffset.UtcNow, CpuGflops = 25,
                GpuName = "measured", GpuGflops = 40
            },
            Acceleration = new([new(Processor.Gpu, "test")], (_, _) => [], () => true)
        };
        await WaitUntilAsync(() => Volatile.Read(ref fixture.Registrations) > before);
        await Task.Delay(350);
        Check(fixture.Registrations == before + 1 && fixture.Uploads == 1 &&
            fixture.Offer is { AutomaticOnnx: true, Engines.GpuVerified: true } && provider.Status().Connected);
        var original = RegionWorker.Intersect(fixture.InitialOffer!, fixture.Offer!);
        Check(!original.AutomaticOnnx && !original.DirectRegions && original.Engines?.GpuVerified == false);
        Console.WriteLine("PASS same connection profile renewal after grant and late calibration, no job interrupted or replayed.");
        policy.ResourcesNow = Resources with { Charging = false };
        provider.Suspend();
        Check(provider.Status() is { Enabled: true, Connected: false, SuspensionReason: "charging" });
        await provider.ChangeAsync(new(false, provider.Status().Generation), default);
        Check(!provider.Status().Enabled);
        await lifetime.CancelAsync();
        await Reject<OperationCanceledException>(() => provider.ChangeAsync(request, default));
        Check(!provider.Status().SignedIn);
        await app.StopAsync();

        await CheckTransferMeasurementsAsync(api);
        await CheckReplacementSourcesAsync(api);
        using var http = Client();
        var artifacts = new MobileArtifacts(http, "test-token", "storage.unit.test");
        var job = fixture.Request.Subtask;
        var address = new ArtifactAddress(job.TaskId, job.Id, TaskUploadFileType.Model, "model", "onnx");
        await CheckDownloads(artifacts, fixture, address);
        await Reject<InvalidDataException>(() => artifacts.DownloadAsync(address, 2, default));
        var lease = Lease(fixture);
        var execution = new PortableExecution(artifacts, new LocalKernel());
        fixture.Files[ArtifactReference.Create(job.TaskId, job.Id, TaskUploadFileType.Input, "t0", "npy")][7] ^= 1;
        await Reject<InvalidDataException>(() => execution.ExecuteAsync(lease, "owner", Resources.Offer(Preferences), default));
        fixture.Storage = "storage.unit.test.invalid";
        await Reject<InvalidDataException>(() => artifacts.DownloadAsync(address, 65536, default));
        Check(fixture.Uploads == 1);
        Console.WriteLine("PASS Android public provider consent, rejection of former private settings, v6 loopback SignalR, CPU Conv, protected I/O and suspension.");
    }

    private static void CheckLongConnection()
    {
        var seen = new RegionWorker.RecentLeases();
        var first = Guid.NewGuid();
        Check(seen.Add(first) && !seen.Add(first));
        var last = first;
        for (int i = 0; i < RegionLimits.CallCeiling; ++i)
        {
            var next = Guid.NewGuid();
            Check(seen.Add(next) && !seen.Add(last) && !seen.Add(next));
            last = next;
        }
        Check(seen.Add(first) && !seen.Add(last));
        Console.WriteLine("PASS bounded lease history across 65,536 assignments on one phone connection.");
    }

    private static async Task CheckKernelGateAsync(Uri api, PhoneTestState fixture)
    {
        var host = new UnavailableKernel();
        var worker = new RegionWorker(api, "storage.unit.test", "owner", "phone", "test-token", () => Resources, host,
            () => throw new Exception("Network activity before a successful engine proof."));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task Register() => worker.RunAsync(() => Preferences, () => throw new Exception("Unexpected registration."),
            () => throw new Exception("Unexpected execution."), limit.Token);
        await Reject<InvalidOperationException>(Register);
        host.Disconnect();
        await Reject<OperationCanceledException>(Register);
        Check(fixture.Registrations == 0 && fixture.Uploads == 0);
    }

    private sealed class UnavailableKernel : IKernelHost, IKernelChannel
    {
        private readonly CancellationTokenSource _lost = new();
        internal void Disconnect() => _lost.Cancel();
        public CancellationToken Disconnected => _lost.Token;
        public Task<IKernelChannel> OpenAsync(CancellationToken ct) => Task.FromResult<IKernelChannel>(this);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new RegionResult([BitConverter.GetBytes(0f)], new(Processor.Cpu, "invalid"), default, []));
        }
    }

    private static async Task CheckTypedLeaseAsync(Uri api)
    {
        Guid source = Guid.NewGuid();
        var fixture = new PhoneTestState(sourceSubtaskId: source, typed: true);
        using var http = new HttpClient(new TestStore(fixture)) { BaseAddress = api };
        var executor = new PortableExecution(new MobileArtifacts(http, "test-token", fixture.Storage),
            new TestKernelHost.TestChannel());
        var lease = Lease(fixture);
        var offer = Resources.Offer(Preferences);

        // A digest and byte count alone cannot distinguish Int32[4] from Int64[2].
        var grant = lease.Subtask.ExecutionSpec;
        var manifest = grant.RegionReuse;
        var name = ArtifactReference.Create(lease.Subtask.TaskId, source, TaskUploadFileType.Input, "t1", "npy");
        var original = fixture.Files[name];
        var wrong = original.ToArray();
        PortableRegionGraph.Header(new(ScalarType.Int32, [4])).CopyTo(wrong, 0);
        fixture.Files[name] = wrong;
        var crossed = manifest.Sources with
        {
            Inputs = [manifest.Sources.Inputs[0], RegionSourceDigests.Compute(manifest.Scope, wrong)]
        };
        var invalid = lease.Subtask with { ExecutionSpec = grant with { RegionReuse = manifest with { Sources = crossed } } };
        await Reject<InvalidDataException>(() => executor.ExecuteAsync(lease with { Subtask = invalid }, "owner", offer, default));
        Check(fixture is { Downloads: 3, Uploads: 0 });

        fixture.Files[name] = original;
        var result = await executor.ExecuteAsync(lease, "owner", offer, default);
        Check(fixture is { Downloads: 6, Uploads: 1 } && fixture.Uploaded!.SequenceEqual(fixture.Expected));
        Check(result.Outputs is OutputReceipt[] receipts && receipts is [{ TensorName: "t2", Format: "npy" } receipt] &&
            receipt.FileUrl == fixture.Receipt && receipt.Sha256 == Convert.ToHexStringLower(SHA256.HashData(fixture.Expected)));
        Check(result.Metrics is { Device: "cpu", SharedMemory: false, AcceleratorBytes: 0, WorkingBytes: 32 });
        Console.WriteLine("PASS reassigned FP32/Int64 Ldexp lease through canonical NPY, private channel and output receipt.");
    }

    private static async Task CheckAcceleratedLeaseAsync(Uri api)
    {
        foreach (bool permitted in new[] { false, true })
        {
            var fixture = new PhoneTestState(new(permitted, false));
            var lease = Lease(fixture);
            Check(lease.Subtask.ExecutionState?.AutomaticOnnx == new AutomaticOnnxDto(permitted, false));
            using var http = new HttpClient(new TestStore(fixture)) { BaseAddress = api };
            int resolutions = 0, runs = 0, customerRuns = 0;
            var target = new ExecutionTarget(Processor.Gpu, "test");
            var acceleration = new PhoneAcceleration([target], (_, allowed) =>
            {
                resolutions++;
                return [new InfiniteGPU.Mobile.Bridge.PhoneConvolution(target, allowed, (_, x, kernel, _) =>
                    {
                        runs++;
                        if (x[0] == 1) customerRuns++;
                        float[] values = new float[4];
                        for (int p = 0; p < 4; p++)
                        for (int k = 0; k < 4; k++)
                            values[p] += x[(p / 2 + k / 2) * 3 + p % 2 + k % 2] * kernel[k];
                        return values;
                    })];
            }, () => true);
            var active = Resources with
            {
                Acceleration = acceleration,
                Calibration = new DeviceMeasurementsDto
                {
                    MetricsVersion = 2, CalibratedAt = DateTimeOffset.UtcNow, CpuGflops = 5,
                    GpuName = "test", GpuGflops = 12
                }
            };
            var executor = new PortableExecution(new MobileArtifacts(http, "test-token", "storage.unit.test"),
                new LocalKernel(), acceleration);
            var offer = active.Offer(Preferences with { Accelerators = true });
            var result = await executor.ExecuteAsync(lease, "owner", offer, default);
            Check(resolutions == (permitted ? 1 : 0));
            // A losing candidate may stop after compilation or any trial. Real input requires all three.
            if (!permitted) Check(runs == 0);
            else if (customerRuns == 0) Check(runs is >= 0 and <= 3);
            else Check(customerRuns == 1 && runs == 4);
            Check(fixture.Uploads == 1 && fixture.Uploaded!.SequenceEqual(fixture.Expected));
            Check(customerRuns == 1
                ? result.Metrics is { Device: "gpu", SharedMemory: true, AcceleratorBytes: 68, WorkingBytes: 68 }
                : result.Metrics is { Device: "cpu", SharedMemory: false, AcceleratorBytes: 0, WorkingBytes: 68 });
        }
        Console.WriteLine("PASS server grant round-trip, synthetic checks, CPU fallback, one upload and actual placement metrics.");
    }

    private static async Task CheckConnectingAsync()
    {
        Check(PhoneResources.CanRun(true, false, false, false)); // display off
        Check(PhoneResources.CanRun(true, true, true, true));
        Check(!PhoneResources.CanRun(true, true, false, true)); // using another app
        Check(!PhoneResources.CanRun(true, true, true, false)); // lock screen lit
        Check(!PhoneResources.CanRun(false, false, false, false));
        Check(!PhoneResources.CanRun(true, null, true, true));

        var policy = new TestPolicy { ServiceAvailable = true };
        var worker = new ConnectingWorker();
        await using var provider = new PhoneProvider(policy, worker, default);
        await provider.ChangeAsync(new(true, provider.Status().Generation, Preferences), default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(policy.Running && !policy.Ready && !provider.Status().Connected);
        worker.Joined.SetResult();
        await WaitUntilAsync(() => policy.Ready && provider.Status().Connected);
        worker.Disconnected.SetResult();
        await WaitUntilAsync(() => !policy.Ready && !provider.Status().Connected);
        Check(policy.Running);
        await provider.StopSharingAsync();
        Check(!policy.Running && !policy.Ready);
        Console.WriteLine("PASS background eligibility and CPU wake lock only between registration and disconnect.");
    }

    private sealed class ConnectingWorker : IRegionWorker
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(Func<ShareSettings> preferences, Action connected, Action completed, CancellationToken ct)
        {
            Started.TrySetResult();
            await Joined.Task.WaitAsync(ct);
            connected();
            await Disconnected.Task.WaitAsync(ct);
            throw new HttpRequestException();
        }
    }

    internal static async Task RecoveryAsync()
    {
        await CheckSharingGuard();
        await CheckSimulatedInterruptionsAsync();
        await CheckConnectingAsync();
        await CheckInterruptedLeaseAsync();
    }

    private static async Task CheckSimulatedInterruptionsAsync()
    {
        // Only this fixture supplies synthetic resource samples. Exercise the real watchdog,
        // connection cancellation and retry delay without calling Suspend on its behalf.
        var policy = new TestPolicy { ServiceAvailable = true };
        var worker = new PausingWorker();
        await using var provider = new PhoneProvider(policy, worker, default);
        await provider.ChangeAsync(new(true, provider.Status().Generation, Preferences), default);
        await WaitUntilAsync(() => policy.Ready && provider.Status().Connected);

        static PhoneResources Network(bool wifi, bool cellular) => Resources with
        {
            Wifi = PhoneResources.CanShareNetwork(wifi, cellular, validated: true, unmetered: true)
        };

        await PauseAndResumeAsync(Network(true, true), Network(false, true), "network");
        await PauseAndResumeAsync(Resources with { Cool = false }, Resources with { Cool = false, Wifi = false },
            "temperature");
        await PauseAndResumeAsync(Resources with { Battery = 24 }, Resources with { Battery = 25, BatteryLow = true },
            "battery");

        int starts = Volatile.Read(ref worker.Starts);
        policy.ResourcesNow = Network(false, true);
        await WaitUntilAsync(() => !policy.Ready && Volatile.Read(ref worker.Stops) == starts);
        await provider.StopSharingAsync();
        policy.ResourcesNow = Network(true, false);
        Check(provider.Status() is { Enabled: false, Connected: false } && !policy.Running && !policy.Ready);
        Check(Volatile.Read(ref worker.Starts) == starts && Volatile.Read(ref worker.Stops) == starts);
        Console.WriteLine("PASS simulated Wi-Fi to cellular, thermal and low battery suspensions, single recovery per interruption and manual stop.");

        async Task PauseAndResumeAsync(PhoneResources blocked, PhoneResources stillBlocked, string reason)
        {
            int before = Volatile.Read(ref worker.Starts);
            policy.ResourcesNow = blocked;
            await WaitUntilAsync(() => !policy.Ready && Volatile.Read(ref worker.Stops) == before);
            Check(policy.Running && provider.Status() is { Enabled: true, Connected: false } status &&
                status.SuspensionReason == reason);
            policy.ResourcesNow = stillBlocked;
            Check(provider.Status().SuspensionReason == reason && !policy.Ready && Volatile.Read(ref worker.Starts) == before);
            policy.ResourcesNow = Resources with { Battery = 25 };
            await WaitUntilAsync(() => policy.Ready && provider.Status().Connected);
            Check(policy.Running && Volatile.Read(ref worker.Starts) == before + 1 &&
                Volatile.Read(ref worker.Stops) == before);
        }
    }

    private static async Task CheckSharingGuard()
    {
        var clock = new TestClock();
        await using (var slow = new PhoneSharingGuard("owner", new("owner", true), true, _ =>
        {
            clock.Advance(9);
            return Task.FromResult<VerifiedIdentity?>(new("owner", true));
        }, () => { }, () => { }, default, clock))
        {
            clock.Advance(45);
            await slow.RefreshAsync(default);
            clock.Advance(45);
            Check(slow.SharingAllowed);
            clock.Advance(1);
            Check(!slow.SharingAllowed);
        }
        int interruptions = 0, revoked = 0, verifications = 0, disabled = 0;
        VerifiedIdentity? identity = new("owner", true);
        bool offline = false;
        var policy = new TestPolicy { ServiceAvailable = true };
        var worker = new PausingWorker();
        await using var provider = new PhoneProvider(policy, worker, default);
        await using var guard = new PhoneSharingGuard("owner", identity, true, _ =>
        {
            Interlocked.Increment(ref verifications);
            if (offline) throw new HttpRequestException();
            return Task.FromResult<VerifiedIdentity?>(identity);
        }, () => { interruptions++; provider.Suspend(); }, () => revoked++, default, clock, disabled: () => disabled++);
        policy.Guard = guard;
        Check(guard.SharingAllowed && !guard.Idle);
        await provider.ChangeAsync(new(true, provider.Status().Generation, Preferences), default);
        Check(provider.Status() is { SharingAllowed: true, Enabled: true, Connected: false, SuspensionReason: "activity" });
        Check(!policy.Ready && policy.Running);
        clock.Advance(45);
        await guard.RefreshAsync(default);
        clock.Advance(14);
        Check(!guard.Idle && worker.Starts == 0);
        clock.Advance(1);
        await WaitUntilAsync(() => provider.Status().Connected);
        Check(guard.Idle && worker.Starts == 1);
        guard.Interact();
        Check(interruptions == 1 && !guard.Idle && !provider.Status().Connected);
        await WaitUntilAsync(() => worker.Stops == 1);
        clock.Advance(60);
        Check(guard.Idle && !guard.SharingAllowed);
        identity = new("owner", false);
        await guard.RefreshAsync(default);
        Check(disabled == 1);
        Check(!guard.SharingAllowed && !provider.Status().Connected);
        identity = new("owner", true);
        await guard.RefreshAsync(default);
        // The resource monitor and the SignalR loop resume independently.
        await WaitUntilAsync(() => policy.Ready && provider.Status().Connected);
        Check(worker.Starts == 2 && policy.Running);
        policy.ResourcesNow = Resources with { Charging = false };
        await WaitUntilAsync(() => !policy.Ready && !provider.Status().Connected && worker.Stops == 2);
        Check(provider.Status() is { Enabled:true, SuspensionReason: "charging" });
        policy.ResourcesNow = Resources with { Wifi = false };
        Check(!policy.Ready && provider.Status().SuspensionReason == "network");
        policy.ResourcesNow = Resources;
        await WaitUntilAsync(() => policy.Ready && provider.Status().Connected);
        Check(worker.Starts == 3);
        provider.SetHostAvailable(false);
        Check(!policy.Ready && !provider.Status().Connected);
        provider.SetHostAvailable(true);
        await WaitUntilAsync(() => policy.Ready && provider.Status().Connected);
        Check(worker.Starts == 4);
        offline = true;
        await guard.RefreshAsync(default);
        Check(!guard.SharingAllowed && !provider.Status().Connected && revoked == 0 && disabled == 1);
        offline = false;
        long staleGeneration = provider.Status().Generation;
        await provider.StopSharingAsync();
        Check(!policy.Running && !policy.Ready && !provider.Status().Enabled);
        await Reject<BridgeException>(() => provider.ChangeAsync(new(true, staleGeneration, Preferences), default));
        guard.SetHostAvailable(false);
        Check(!guard.Idle && !guard.SharingAllowed);
        int count = verifications;
        guard.SetHostAvailable(true);
        await WaitUntilAsync(() => verifications > count && guard.SharingAllowed);
        clock.Advance(60);
        await guard.RefreshAsync(default);
        Check(guard.Idle && guard.SharingAllowed && !provider.Status().Enabled && worker.Starts == 4 && !policy.Ready);
        identity = new("other", true);
        await guard.RefreshAsync(default);
        Check(!guard.SharingAllowed && revoked == 1);
        Console.WriteLine("PASS 60 s of inactivity, immediate input pause, 45 s policy check, service stop, charger, Wi-Fi, resume, veto and manual stop.");
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(20, limit.Token);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _time);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(GetTimestamp());
        public void Advance(long seconds) => Interlocked.Add(ref _time, 1000 * seconds);
    }

    private sealed class PausingWorker : IRegionWorker
    {
        public int Starts;
        public int Stops;
        public async Task RunAsync(Func<ShareSettings> preferences, Action connected, Action completed, CancellationToken ct)
        {
            Interlocked.Increment(ref Starts);
            connected();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Interlocked.Increment(ref Stops); }
        }
    }

    private static async Task CheckTransferMeasurementsAsync(Uri api)
    {
        var clock = new TestClock();
        var transfers = new TransferMetrics(clock);
        var fixture = new PhoneTestState();
        using var client = new HttpClient(new TestStore(fixture, clock)) { BaseAddress = api };
        var artifacts = new MobileArtifacts(client, "test-token", "storage.unit.test", transfers: transfers);
        var lease = Lease(fixture);
        var job = lease.Subtask;
        var address = new ArtifactAddress(job.TaskId, job.Id, TaskUploadFileType.Input, "t0", "npy");
        byte[] payload = new byte[250_000];
        fixture.Files[address.ToString()] = payload;
        await Reject<InvalidDataException>(() => artifacts.DownloadAsync(address, 10, default));
        Check(transfers.Read() == default);
        await artifacts.DownloadAsync(address, payload.Length, default);
        Check(transfers.Read() is { DownloadMbps: 2, UploadMbps: null, Revision: 1 });
        await artifacts.CopyAsync(address, Stream.Null, payload.Length, (_, _) => { }, default);
        await artifacts.UploadAsync(lease, "t2", new byte[500_000], default);
        var snapshot = transfers.Read();
        Check(snapshot is { DownloadMbps: 2, UploadMbps: 4, Revision: 3 });
        var offer = Resources.Offer(Preferences, snapshot);
        Check(offer is { NetworkDownloadMbps: 2, NetworkUploadMbps: 4,
            Measurements: { NetworkDownlinkMbps: 2, NetworkUplinkMbps: 4 } });
        Check(new TransferMetrics(clock).Read() == default);
        clock.Advance(899);
        Check(transfers.Read() is { DownloadMbps: null, UploadMbps: 4 });
        clock.Advance(1);
        Check(transfers.Read() is { DownloadMbps: null, UploadMbps: null });
        Console.WriteLine("PASS completed mobile transfers, shared rates, independent expiry and account isolation.");
    }

    private static async Task CheckDownloads(MobileArtifacts files, PhoneTestState fixture, ArtifactAddress source)
    {
        await using var saved = new MemoryStream();
        long length = fixture.Files[source.ToString()].Length;
        long position = -1;
        await files.CopyAsync(source, saved, length, (received, total) =>
        {
            Check(received >= position && total == length);
            position = received;
        }, default);
        Check(position == length && saved.ToArray().AsSpan().SequenceEqual(fixture.Files[source.ToString()]));
        await Reject<InvalidDataException>(() => files.CopyAsync(source, saved, length - 1, (_, _) => { }, default));
        Check(PhoneDownloads.Filename(source with { InputName = "../data", FileExtension = "apk" }) ==
            "InfiniteGPU-___data.bin");
        var target = new BlockedDownload();
        var done = new TaskCompletionSource<PhoneDownloadProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var downloads = new PhoneDownloads(new("https://client.infinitegpu.test"), "never-sent", default);
        var request = new FileRequest(Guid.NewGuid(), source.ToString());
        Check(downloads.TryStart(request, target, progress => done.TrySetResult(progress)));
        Check(!downloads.TryStart(request, target, _ => { }));
        Check(!downloads.Cancel(Guid.NewGuid()) && downloads.Cancel(request.Id));
        var canceled = await done.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(canceled.Id == request.Id && canceled.Phase == "canceled");

        using var lifetime = new CancellationTokenSource();
        var oldTarget = new BlockedDownload();
        int lateEvents = 0;
        await using (var oldAccount = new PhoneDownloads(new("https://client.infinitegpu.test"), "never-sent", lifetime.Token))
        {
            Check(oldAccount.TryStart(request, oldTarget, _ => Interlocked.Increment(ref lateEvents)));
            await oldTarget.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lifetime.CancelAsync();
            Throws<OperationCanceledException>(() => oldAccount.TryStart(request, oldTarget, _ => { }));
        }
        Check(lateEvents == 0);
        Console.WriteLine("PASS pending file save canceled on sign-out without events to a subsequent account.");
    }

    private sealed class BlockedDownload : IPhoneDestination
    {
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> SaveAsync(string filename, Func<Stream, long, Task> write, CancellationToken ct)
        {
            Opened.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        }
    }

    private static RegionLease Lease(PhoneTestState fixture) => JsonSerializer.Deserialize(
        JsonSerializer.Serialize(fixture.Request, JsonSerializerOptions.Web), ProviderJson.Default.RegionLease)!;

    private static void CheckRestrictions(PhoneTestState fixture)
    {
        foreach (var unavailable in new[]
        {
            Resources with { HostEligible = false }, Resources with { Cool = false }, Resources with { Battery = 24 },
            Resources with { Charging = false }, Resources with { PowerSaving = true }, Resources with { Wifi = false },
            Resources with { SharingAllowed = false }, Resources with { Idle = false },
            Resources with { LowMemory = true }, Resources with { AvailableRam = GiB }, Resources with { AvailableDisk = GiB }
        })
        {
            Throws<InvalidOperationException>(() => unavailable.Offer(Preferences));
            Check(!unavailable.SharingAllowed || unavailable.Suspension != null);
        }
        foreach (var settings in new[]
        {
            Preferences with { RamGiB = 9 }, Preferences with { ConsentVersion = 1 }
        }) Throws<BridgeException>(() => Resources.Offer(settings));
        var lease = Lease(fixture);
        var offer = Resources.Offer(Preferences);
        foreach (var invalid in new[]
        {
            lease with { ProviderUserId = "other" }, lease with { LeaseId = Guid.Empty },
            lease with { GraphBytes = 0 },
            lease with { Subtask = lease.Subtask with { ParametersJson = new string('é', 70000) } },
            lease with { Subtask = lease.Subtask with { ExecutionSpec = lease.Subtask.ExecutionSpec with { ExpectedModelSha256 = "bad" } } },
            lease with { Subtask = lease.Subtask with { TaskType = TaskType.Train } },
            lease with { Subtask = lease.Subtask with { ExecutionSpec = lease.Subtask.ExecutionSpec with { PortableProfile = null } } },
            lease with { Subtask = lease.Subtask with { ResourceRequirements = lease.Subtask.ResourceRequirements with { RequiresGpu = true } } }
        }) Throws<InvalidDataException>(() => PortableExecution.Authorize(invalid, "owner", offer));
        PortableExecution.Authorize(lease with { Personal = true }, "owner", offer);
        Throws<InvalidDataException>(() => PortableExecution.Authorize(lease, "owner", offer with { PersonalOnly = true }));
        var graph = fixture.Files[lease.Subtask.ExecutionSpec.OnnxModelUrl];
        Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph[..^1], default));
        Throws<InvalidDataException>(() => PortableRegionGraph.Read(new byte[PortableRegionGraph.MaximumGraphBytes + 1], default));
        Throws<OperationCanceledException>(() => PortableRegionGraph.Read(graph, new(true)));
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Throws<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!success) throw new Exception($"Provider test failed at line {line}.");
    }

    private sealed class TestPolicy : IPhonePolicy
    {
        internal volatile PhoneResources ResourcesNow = Resources;
        internal PhoneSharingGuard? Guard;
        internal bool ServiceAvailable;
        internal volatile bool Ready;
        public void SetReady(bool enabled) => Ready = enabled;
        public readonly List<bool> DirectChanges = [];
        public void SetDirect(bool requested)
        {
            Check(Running);
            DirectChanges.Add(requested);
        }
        internal ShareSettings? Saved;
        public PhoneResources Sample() => Guard == null ? ResourcesNow : ResourcesNow with
        {
            Idle = Guard.Idle, SharingAllowed = Guard.SharingAllowed
        };
        public bool Running { get; private set; }
        public Task StartAsync(ShareSettings settings, CancellationToken ct)
        {
            Check(!Running);
            if (!ServiceAvailable) throw new BridgeException(BridgeError.Unsupported);
            Running = true;
            return Task.CompletedTask;
        }
        public void Stop() => Running = false;
        public Task<ShareSettings?> ReadAsync(CancellationToken ct) => Task.FromResult(Saved);
        public Task WriteAsync(ShareSettings settings, CancellationToken ct) { Saved = settings; return Task.CompletedTask; }
    }

    private sealed class TestStore(PhoneTestState state, TestClock? transferClock = null, string? receipt = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var response = new HttpResponseMessage { RequestMessage = request };
            if (uri.IsLoopback)
            {
                Check(request.Headers.Authorization?.ToString() == "Bearer test-token");
                if (request.Method == HttpMethod.Get)
                {
                    Check(state.Files.ContainsKey(uri.PathAndQuery));
                    Interlocked.Increment(ref state.Downloads);
                    state.DownloadStarted?.TrySetResult();
                    if (state.ContinueDownload != null) await state.ContinueDownload.Task.WaitAsync(ct);
                    response.StatusCode = HttpStatusCode.Redirect;
                    response.Headers.Location = new Uri("https://" + state.Storage + uri.PathAndQuery);
                }
                else
                {
                    Check(request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/tasks/upload-url");
                    var body = await request.Content!.ReadFromJsonAsync(ProviderJson.Default.UploadBody, ct);
                    Check(body!.LeaseId == state.Request.LeaseId && body.SubtaskId == state.Request.Subtask.Id &&
                        body.FileType == (int)TaskUploadFileType.Output && body.InputName == "t2");
                    response.Content = JsonContent.Create(new { blobUri = receipt ?? state.Receipt,
                        uploadUri = "https://storage.unit.test/output", expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(2) });
                }
            }
            else
            {
                Check(request.Headers.Authorization == null && uri.IdnHost == "storage.unit.test" && uri.Scheme == "https");
                transferClock?.Advance(1);
                if (request.Method == HttpMethod.Get)
                    response.Content = new ByteArrayContent(state.Files[uri.PathAndQuery]);
                else
                {
                    Check(request.Method == HttpMethod.Put && uri.AbsolutePath == "/output");
                    state.Uploads++;
                    state.Uploaded = await request.Content!.ReadAsByteArrayAsync(ct);
                    response.StatusCode = HttpStatusCode.Created;
                }
            }
            return response;
        }
    }
}
