using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.PartitionTests;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>One desktop worker per child process. Credentials never enter the command line.</summary>
internal sealed partial class ProviderProcess : IAsyncDisposable
{
    internal static readonly Func<AppDbContext, bool, CancellationToken, Task<int>> Connected =
        EF.CompileAsyncQuery((AppDbContext db, bool personal, CancellationToken ct) =>
            db.Devices.AsNoTracking().Count(d => d.IsConnected &&
                d.ProtocolVersion == HardwareCapabilitiesDto.ProfileProtocol &&
                d.MaxConcurrentTasks == 1 && d.PersonalOnly == personal));

    private sealed record Boot(Uri Api, int StoragePort, string Device, string Token, bool Personal,
        bool Constrained, bool Profile, string? Frozen, bool ExpectRelease, RestartProbe? Restart);
    internal sealed record Summary(int Id, int Executions, long Received, long Sent,
        int Starts, int Replacements, int Reuses, long IsolatedBytes,
        int Trainers, int Reducers, int Steps);
    private readonly Process _child;
    private readonly Task<string> _errors;
    private bool _disposed;

    private ProviderProcess(Process child, string user)
    {
        _child = child;
        Device = $"{user}-pc";
        _errors = child.StandardError.ReadToEndAsync();
    }

    internal int Id => _child.Id;
    internal string Device { get; }
    internal long WorkingSet { get { _child.Refresh(); return _child.HasExited ? 0 : _child.WorkingSet64; } }

    public static async Task<ProviderProcess> StartAsync(Uri host, int storagePort, string user,
        string token, bool personal, bool constrained, bool profile, CancellationToken ct, string? frozen = null,
        bool computeOnly = false, bool expectRelease = false, RestartProbe? restart = null)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Missing executable.");
        var info = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        if (computeOnly) info.ArgumentList.Add("--compute-only");
        info.ArgumentList.Add("--provider");
        ConfigureNativeProcess(info);
        info.Environment["DOTNET_PROCESSOR_COUNT"] = restart == null ? "2" : "1";
        info.Environment["DOTNET_GCConserveMemory"] = "9";
        var child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start the provider.");
        var provider = new ProviderProcess(child, user);
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new Boot(host, storagePort, provider.Device, token,
                personal, constrained, profile, frozen, expectRelease, restart)));
            var ready = await child.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (ready != "READY") throw new InvalidOperationException("Could not start the desktop worker.");
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    public async Task<Summary> FinishAsync(CancellationToken ct)
    {
        _child.StandardInput.Close();
        string? text = await _child.StandardOutput.ReadLineAsync(ct);
        await _child.WaitForExitAsync(ct);
        if (_child.ExitCode != 0 || text == null) throw new InvalidOperationException("The provider failed.");
        return JsonSerializer.Deserialize<Summary>(text)!;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_child.HasExited)
            {
                _child.StandardInput.Close();
                // Allow the provider to wait for its native worker and remove the private image/profile.
                try { await _child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(24)); }
                catch (TimeoutException)
                {
                    if (!_child.HasExited) _child.Kill(entireProcessTree: true);
                    await _child.WaitForExitAsync();
                }
            }
            var diagnostics = await _errors;
            if (!string.IsNullOrWhiteSpace(diagnostics)) Console.Error.WriteLine($"Provider {_child.Id}: {diagnostics}");
        }
        finally { _child.Dispose(); }
    }

    public static async Task<int> RunAsync(CancellationToken ct)
    {
        var boot = JsonSerializer.Deserialize<Boot>(await Console.In.ReadLineAsync(ct) ?? string.Empty)!;
        if (boot.Api is not { Scheme: "http", Host: "127.0.0.1", IsLoopback: true })
            throw new InvalidOperationException("This test only accepts a loopback host.");
        // The heartbeat interval is also the deadline for a SignalR acknowledgement. A shorter
        // test-only interval can cancel valid work during a cold LocalDB or native worker start.
        var desktop = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("TestHost/desktop.json").Build();
        int heartbeat = desktop.GetValue<int>("Execution:HeartbeatSeconds");
        if (heartbeat is < 2 or > 60) throw new InvalidDataException("Execution:HeartbeatSeconds");
        var settings = new ExecutionSettings
        {
            LocalStoragePort = boot.StoragePort, StorageHost = "unused.invalid", TransferSeconds = 30,
            RetrySeconds = 2, HeartbeatSeconds = heartbeat, MaxArtifactMiB = 128, MaxInputMiB = 16,
            MaxCacheMiB = 192, MaxSessionModelMiB = 96, SessionIdleSeconds = boot.ExpectRelease ? 180 : 15,
            Language = new() { MemoryMiB = 4096, CacheMiB = 8192, Threads = 2 }
        };
        var cacheFolder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"worker-{Guid.NewGuid():N}"));
        try
        {
            if (boot.Restart != null) settings.PreviewRoot = RestartDirectory(boot.Restart.Profile).FullName;
            using var transport = new LocalHttp(boot.Api.Port, boot.StoragePort, provider: true);
            using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = boot.Api };
            using var runtime = new OnnxRuntimeService(settings);
            var transfers = new TransferMetrics();
            var artifacts = new ArtifactClient(http, settings, transfers);
            var tokenizer = new TokenizerService();
            var parser = new OnnxParsingService();
            var partitioner = new OnnxPartitionerService(parser, new OnnxSizeService(ExecutionAdmission.InstalledKernels));
            await using var worker = new BackgroundWorkService(new DeviceIdentifierService(boot.Device),
                settings, runtime, artifacts, new LanguageNodeClient(http, settings, transfers), http,
                new InputParsingService(artifacts, tokenizer, settings),
                new OutputParsingService(http, artifacts, tokenizer, settings, transfers),
                parser, partitioner, new OnnxModelCompilerService(parser, partitioner), new HardwareMetricsService(boot.Constrained),
                transfers, new ModelCacheService(settings, cacheFolder.FullName), new TelemetryService())
            {
                CreateGraphClient = boot.Frozen is { } root
                    ? () => FrozenFixture.CreateHub(root, static handler => new RangeMeter(handler))
                    : static () => new HubClient()
            };
            await worker.UpdateAuthTokenAsync(boot.Token);
            if (boot.Restart != null) await CheckBootAsync(worker, boot.Restart.Step);
            else if (boot.Personal)
            {
                if (worker.IsSharingEnabled) throw new InvalidOperationException("Public sharing must be off.");
            }
            else await worker.ApplySharingAsync(worker.SharingStatus.Generation, new SharingPreferences(Enabled: true));
            while (!worker.IsConnected) await Task.Delay(50, ct);
            Console.WriteLine("READY");
            if (boot.Profile) await MonitorAsync(runtime, transport, cacheFolder, ct);
            else await Console.In.ReadLineAsync(ct);
            var isolation = runtime.InferenceStatistics;
            var training = runtime.TrainingStatistics;
            // The requester can see the final output before SubmitResult returns to the
            // desktop. Only that acknowledgement advances the completed job counter.
            int dispatched = isolation.Starts + isolation.Replacements + isolation.Reuses + training.Trainers;
            long started = Stopwatch.GetTimestamp();
            while (worker.SharingStatus.LastHour < dispatched)
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(heartbeat))
                    throw new TimeoutException($"Only {worker.SharingStatus.LastHour} of {dispatched} isolated jobs acknowledged.");
                await Task.Delay(20, ct);
            }
            if (boot.ExpectRelease)
            {
                long close = Stopwatch.GetTimestamp();
                while ((isolation = runtime.InferenceStatistics).ResidentBytes != 0)
                {
                    if (Stopwatch.GetElapsedTime(close) > TimeSpan.FromSeconds(5))
                        throw new TimeoutException("Region close retained a native worker.");
                    await Task.Delay(25, ct);
                }
            }
            var summary = new Summary(Environment.ProcessId, worker.SharingStatus.LastHour, transport.Received, transport.Sent,
                isolation.Starts, isolation.Replacements, isolation.Reuses, isolation.ResidentBytes,
                training.Trainers, training.Reducers, training.Steps);
            await worker.UpdateAuthTokenAsync(null);
            Console.WriteLine(JsonSerializer.Serialize(summary));
            return 0;
        }
        finally
        {
            foreach (var file in cacheFolder.EnumerateFiles()) file.Delete();
            cacheFolder.Delete();
        }
    }
}
