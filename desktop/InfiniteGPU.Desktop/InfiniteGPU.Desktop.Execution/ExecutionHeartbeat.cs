using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts;
using Microsoft.Extensions.Configuration;

namespace InfiniteGPU.Desktop.Services;

internal sealed record LanguageBudget(int MemoryMiB, int CacheMiB, int Threads);

public sealed class LanguageNodeSettings
{
    public bool Enabled { get; set; }
    public int MemoryMiB { get; set; }
    public int CacheMiB { get; set; }
    public int Threads { get; set; }
    public int ExpandedMemoryMiB { get; set; }
    public int ExpandedCacheMiB { get; set; }
    public int ExpandedThreads { get; set; }
    public string ProjectionDevice { get; set; } = "cpu";
    public int DirectXMiB { get; set; } = 1024;
    public int ContextTokens { get; set; }
    public int MaxSeconds { get; set; }
    public int AdditionalTransferSeconds { get; set; }
    public bool DirectConnections { get; set; }
    public string[] StunServers { get; set; } = [];

    internal LanguageBudget Standard => new(MemoryMiB, CacheMiB, Threads);

    // The opt-in is tied to one sharing session. Leave room both for the OS and existing applications.
    internal LanguageBudget? LargerOffer(double? totalGiB, double? freeGiB, double? freeDiskGiB, int processors)
    {
        if (!Enabled || ExpandedMemoryMiB == 0 || totalGiB is not > 0 || freeGiB is not > 0 ||
            freeDiskGiB is not > 0 || freeGiB > totalGiB || !double.IsFinite(totalGiB.Value) ||
            !double.IsFinite(freeDiskGiB.Value) || processors < 1) return null;
        var memory = (int)Math.Min(ExpandedMemoryMiB,
            Math.Floor(Math.Min(totalGiB.Value * 0.5, freeGiB.Value * 0.75)) * 1024);
        var cache = (int)Math.Min(ExpandedCacheMiB, Math.Floor(freeDiskGiB.Value * 0.6) * 1024);
        if (memory <= MemoryMiB || cache < CacheMiB) return null;
        return new(memory, cache, Math.Max(Threads, Math.Min(ExpandedThreads, processors / 2)));
    }

    internal void Validate()
    {
        if (Enabled && (MemoryMiB < 128 || CacheMiB < 1 ||
            ProjectionDevice is not ("cpu" or "auto" or "directx") || DirectXMiB < 32 ||
            ExpandedMemoryMiB != 0 && (ExpandedMemoryMiB < MemoryMiB || ExpandedCacheMiB < CacheMiB ||
                ExpandedThreads < Threads || ExpandedThreads > 1024) ||
            Threads is < 1 or > 1024 || ContextTokens is < 128 or > 16777216 || MaxSeconds is < 30 or > 604800 ||
            AdditionalTransferSeconds is < 0 or > 86400))
            throw new InvalidDataException("Invalid language worker limits.");
    }
}

public sealed class ExecutionSettings : InfiniteGPU.Runtime.IInferenceSessionLimits
{
    internal long SharingMemoryBytes { get; set; } = long.MaxValue;
    internal int SharingThreads { get; set; } = 2;
    public LanguageNodeSettings Language { get; set; } = new();
    public int HeartbeatSeconds { get; set; }
    public int RetrySeconds { get; set; }
    public int TransferSeconds { get; set; }
    public string StorageHost { get; set; } = string.Empty;
    public int LocalStoragePort { get; set; }
    public int MaxArtifactMiB { get; set; }
    public int MaxCacheMiB { get; set; }
    public int MaxCachedModels { get; set; } = 256;
    public int MaxInputMiB { get; set; }
    public int SessionIdleSeconds { get; set; }
    public int MaxSessionModelMiB { get; set; }
    // -2 benchmarks available hardware, -1 disables DirectML, 0..63 pin one DXGI index.
    public int DirectMlAdapterIndex { get; set; } = -2;

    internal string? PreviewRoot { get; set; }

    public static ExecutionSettings Load()
    {
        var config = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json")
            .AddEnvironmentVariables("INFINITEGPU_").Build();
        var value = config.GetRequiredSection("Execution").Get<ExecutionSettings>();
        if (value is null || value.HeartbeatSeconds is < 2 or > 60 || value.RetrySeconds is < 1 or > 300 ||
            value.TransferSeconds is < 1 or > 86400 || string.IsNullOrWhiteSpace(value.StorageHost) ||
            value.MaxArtifactMiB is < 1 or > 2047 || value.MaxInputMiB is < 1 or > 2047 || value.MaxCacheMiB < 0 ||
            value.MaxCachedModels is < 1 or > 4096 ||
            value.SessionIdleSeconds is < 0 or > 600 || value.MaxSessionModelMiB < 0 ||
            value.MaxSessionModelMiB > value.MaxArtifactMiB || value.DirectMlAdapterIndex is < -2 or > 63)
            throw new InvalidDataException("Invalid Execution configuration.");
        value.Language.Validate();
        return value;
    }
}

/// <summary>Coalesces progress updates while keeping long downloads, compute and uploads leased.</summary>
internal sealed class ExecutionHeartbeat : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private Task _renewal = Task.CompletedTask;
    private int _progress = 5;

    public ExecutionHeartbeat(ITaskHub hub, Guid subtask, Guid lease, CancellationTokenSource work, TimeSpan interval)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
        _loop = RenewAsync(hub, subtask, lease, work, interval);
    }

    public Task ReportAsync(int progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Volatile.Write(ref _progress, Math.Clamp(progress, 5, 99));
        return Task.CompletedTask;
    }

    private async Task RenewAsync(ITaskHub hub, Guid subtask, Guid lease, CancellationTokenSource work, TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                _renewal = hub.ReportLeaseProgress(subtask, lease, Volatile.Read(ref _progress));
                await _renewal.WaitAsync(interval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception)
        {
            // No updates or output may be sent on an expired/disconnected reservation.
            await work.CancelAsync().ConfigureAwait(false);
        }
    }

    // Cancellation stops the timer and abandons WaitAsync, but does not stop
    // an RPC in progress. Drain it before renewing explicitly for a final proof.
    internal async ValueTask StopRenewingAsync(TimeSpan timeout, CancellationToken ct)
    {
        await StopTimerAsync().ConfigureAwait(false);
        await _renewal.WaitAsync(timeout, ct).ConfigureAwait(false);
    }

    private async ValueTask StopTimerAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopTimerAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}
