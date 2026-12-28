using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.Desktop.Services;

public sealed record LanguageNodeReceipt(int ProcessId, long Bytes, long Transferred, int Version,
    int Positions, long Sent, long Received, int DirectLinks, long GpuForwardCalls = 0, long GpuBackwardCalls = 0);

/// <summary>Starts a trusted, bundled worker. It receives a one-job ticket, never the desktop access token.</summary>
public sealed class LanguageNodeClient
{
    private readonly HttpClient _http;
    private readonly LanguageNodeSettings _limits;
    private LanguageBudget _budget;
    private sealed record Adapter(long Luid, int BudgetMiB);
    private volatile Adapter? _adapter;
    private sealed record Observation(long Luid, int Threads, long Observed, ProjectionTimingsDto Timings);
    private volatile Observation? _projection;
    private readonly string _binary;
    private readonly string _cache;
    private readonly string _storage;
    private readonly bool _diagnostics;
    private readonly TransferMetrics? _transfers;
    private readonly Lazy<double> _bandwidth = new(MeasureBandwidth);
    public bool Enabled => _limits.Enabled && File.Exists(_binary);
    internal int Threads => _budget.Threads;
    internal string CacheDirectory => _cache;
    public long CacheBytes => _budget.CacheMiB * 1048576L;
    public long MemoryBytes => _budget.MemoryMiB * 1048576L;
    public double BandwidthGBps => _bandwidth.Value;

    public LanguageNodeClient(HttpClient http, ExecutionSettings settings, TransferMetrics? transfers = null) :
        this(http, settings.Language, Path.Combine(AppContext.BaseDirectory, "Language", "InfiniteGPU.Node.exe"),
            settings.StorageHost, settings.PreviewRoot is { } root ? Path.Combine(root, "Weights") : null,
            settings.PreviewRoot != null)
    {
        _transfers = transfers;
    }

    internal LanguageNodeClient(HttpClient http, LanguageNodeSettings limits, string executable, string storage,
        string? cache, bool diagnostics)
    {
        limits.Validate();
        _http = http;
        _limits = limits;
        _budget = limits.Standard;
        _binary = Path.GetFullPath(executable);
        _storage = storage;
        _cache = Path.GetFullPath(cache ?? TensorCache.ProviderRoot);
        _diagnostics = diagnostics && http.BaseAddress?.IsLoopback == true;
    }

    internal IReadOnlyList<string> CachedModels(CancellationToken ct) => !Enabled ? [] :
        TensorCache.ProviderInventory(_cache, ct: ct).Select(x => x.Layers.Slice is { } slice
            ? LanguageStageDto.TensorKey(x.Repository, x.Commit, slice.Index == 0, slice.FirstHead, slice.Heads,
                slice.FirstNeuron, slice.Neurons, slice.FirstToken, slice.TokenCount)
            : x.RequiresTensorProtocol ? LanguageStageDto.TensorLayerKey(x.Repository, x.Commit, x.Layers.Start, x.Layers.Count)
            : LanguageStageDto.CacheKey(x.Repository, x.Commit, x.Layers.Start, x.Layers.Count)).ToArray();

    internal void UseBudget(LanguageBudget? approved)
    {
        if (Enabled && approved != null && (approved.MemoryMiB < 128 ||
            approved.MemoryMiB > Math.Max(_limits.MemoryMiB, _limits.ExpandedMemoryMiB) ||
            approved.CacheMiB < 1 || approved.CacheMiB > Math.Max(_limits.CacheMiB, _limits.ExpandedCacheMiB) ||
            approved.Threads < 1 || approved.Threads > Math.Max(_limits.Threads, _limits.ExpandedThreads)))
            throw new InvalidOperationException("Sharing allowance exceeds configured limits.");
        _budget = approved ?? _limits.Standard;
        if (Enabled && Directory.Exists(_cache))
        {
            using var cache = new TensorCache(_cache, CacheBytes);
            cache.TrimToLimit();
        }
    }

    internal void ConfigureAdapter(long? luid, long freeBytes, double? cpuSpeed, double? gpuSpeed)
    {
        // A provider can earn the CPU rate for a language reservation. A GPU is an optional local optimization.
        var allowance = Math.Min(_limits.DirectXMiB, ProcessBudget.ProjectionMiB(freeBytes));
        // The isolated worker measures the actual projection signature. Peak GFLOPS alone
        // cannot tell whether uploads, tiling and readback are worthwhile on this adapter.
        _adapter = luid.HasValue && allowance >= ProcessBudget.ProjectionProbeMiB &&
            _limits.ProjectionDevice is "auto" or "directx"
            ? new(luid.Value, (int)allowance) : null;
        if (_projection is { } saved && _adapter?.Luid != saved.Luid) _projection = null;
    }

    internal ProjectionTimingsDto? ProjectionTimings(long? luid) =>
        Enabled && _limits.ProjectionDevice == "auto" && _projection is { } saved &&
        saved.Luid == luid && saved.Threads == Threads &&
        Stopwatch.GetElapsedTime(saved.Observed) < TimeSpan.FromMinutes(10) ? saved.Timings : null;

    internal ProjectionAdapter? PipelineAdapter(bool allowed) =>
        allowed && _adapter is { } adapter
            ? new(adapter.Luid, (long)adapter.BudgetMiB << 20, _limits.ProjectionDevice == "auto") : null;

    private static double MeasureBandwidth()
    {
        // Sustained copy bandwidth is a better initial proxy for dense decoding than theoretical GPU TOPS.
        var left = new byte[8 * 1024 * 1024];
        var right = new byte[left.Length];
        left.AsSpan().Fill(11);
        left.CopyTo(right, 0);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 6; i++)
        {
            left.AsSpan().CopyTo(right);
            (left, right) = (right, left);
        }
        GC.KeepAlive(right);
        return Math.Clamp(6.0 * left.Length / Stopwatch.GetElapsedTime(start).TotalSeconds / 1e9, 0.1, 10000);
    }

    public async Task<LanguageNodeReceipt> RunAsync(ExecutionRequestedDto grant, string token,
        Func<int, CancellationToken, Task> progress, CancellationToken ct, Func<bool>? acceleratorsAllowed = null)
    {
        if (!Enabled || grant.Subtask.ExecutionSpec?.Language is not { } stage ||
            stage.PeakBytes > MemoryBytes || stage.DiskBytes > CacheBytes || grant.LeaseId == Guid.Empty)
            throw new InvalidOperationException("The assigned language stage is not supported on this device.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long requestedAt = Stopwatch.GetTimestamp();
        lifetime.CancelAfter(TimeSpan.FromSeconds(_limits.MaxSeconds));
        var affected = lifetime.Token;
        using var lease = new HttpRequestMessage(HttpMethod.Post, "/api/tasks/language/lease")
        {
            Content = JsonContent.Create(new LanguageTicketRequest(grant.Subtask.Id, grant.LeaseId))
        };
        lease.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _http.SendAsync(lease, HttpCompletionOption.ResponseHeadersRead, affected);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8192, affected);
        var join = await response.Content.ReadFromJsonAsync<LanguageTicketDto>(affected);
        if (join?.Ticket is not { Length: 64 }) throw new InvalidDataException("No cluster ticket.");
        if (join.AdditionalTransferSeconds > 0 && _limits.AdditionalTransferSeconds > 0)
        {
            int extra = Math.Min(join.AdditionalTransferSeconds, _limits.AdditionalTransferSeconds);
            var remaining = TimeSpan.FromSeconds(_limits.MaxSeconds + extra) - Stopwatch.GetElapsedTime(requestedAt);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("The assignment expired during admission.");
            lifetime.CancelAfter(remaining);
        }

        var adapter = acceleratorsAllowed?.Invoke() == false ? null : _adapter;
        var start = CreateProcess(adapter);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the language worker.");
        var error = ReadErrorsAsync(child, affected);
        try
        {
            string setup = JsonSerializer.Serialize(new { ticket = join.Ticket, api = _http.BaseAddress });
            await child.StandardInput.WriteLineAsync(setup.AsMemory(), affected);
            await child.StandardInput.FlushAsync(affected);
            long bytes = 0, transferred = 0;
            LanguageNodeReceipt? result = null;
            ProjectionTimingsDto? timings = null;
            while (await child.StandardOutput.ReadLineAsync(affected) is { } line)
            {
                if (line.Length > 16384) throw new InvalidDataException("Invalid node status.");
                using var status = JsonDocument.Parse(line);
                var data = status.RootElement;
                if (!data.TryGetProperty("phase", out var phase)) continue;
                if (phase.GetString() == "weights")
                {
                    var transfer = data.GetProperty("transfer");
                    bytes = transfer.GetProperty("assignedBytes").GetInt64();
                    transferred = transfer.GetProperty("downloadedBytes").GetInt64();
                    if (transferred > 0 && data.TryGetProperty("fetchMs", out var elapsed) &&
                        elapsed.GetDouble() is > 0 and <= 3600000)
                        _transfers?.Record(false, transferred, TimeSpan.FromMilliseconds(elapsed.GetDouble()));
                }
                if (phase.GetString() == "weight-groups")
                {
                    long cumulative = data.GetProperty("traffic").GetProperty("downloadedBytes").GetInt64();
                    if (cumulative < transferred) throw new InvalidDataException("Invalid cumulative weight transfer.");
                    transferred = cumulative;
                    continue;
                }
                if (phase.GetString() == "committed")
                {
                    var hasGpu = data.TryGetProperty("directX", out var dx) && dx.ValueKind == JsonValueKind.Object;
                    if (adapter != null && _limits.ProjectionDevice == "auto" &&
                        (!hasGpu || !dx.GetProperty("recovered").GetBoolean()) &&
                        data.TryGetProperty("projections", out var raw) && raw.ValueKind == JsonValueKind.Object)
                        timings = raw.Deserialize<ProjectionTimingsDto>(JsonSerializerOptions.Web);
                    result = new LanguageNodeReceipt(child.Id, bytes, transferred,
                        data.GetProperty("version").GetInt32(), data.GetProperty("positions").GetInt32(),
                        data.GetProperty("sent").GetInt64(), data.GetProperty("received").GetInt64(),
                        data.GetProperty("directLinks").GetInt32(),
                        hasGpu ? dx.GetProperty("forwardCalls").GetInt64() : 0,
                        hasGpu ? dx.GetProperty("backwardCalls").GetInt64() : 0);
                }
                else await progress(data.GetProperty("percent").GetInt32(), affected);
            }
            await child.WaitForExitAsync(affected);
            await error;
            if (child.ExitCode != 0 || result == null)
                throw new InvalidOperationException("Distributed computation did not reach the commit barrier.");
            // Only a committed, clean exit can contribute to the next offer. Do not retain
            // stale advice after driver recovery, an unsupported probe or a change of adapter.
            if (adapter != null && ReferenceEquals(adapter, _adapter))
                _projection = timings is { Valid: true } && acceleratorsAllowed?.Invoke() != false
                    ? new(adapter.Luid, Threads, Stopwatch.GetTimestamp(), timings) : null;
            return result;
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await child.WaitForExitAsync(CancellationToken.None);
            }
            try { await error; } catch (OperationCanceledException) { }
        }
    }

    private async Task ReadErrorsAsync(Process process, CancellationToken ct)
    {
        while (await process.StandardError.ReadLineAsync(ct) is { } line)
        {
            // Diagnostics are for local test runs only. Never print URLs, serialized job inputs or credentials.
            if (_diagnostics && !line.Contains("://", StringComparison.Ordinal) &&
                (line.StartsWith("Node operation failed", StringComparison.Ordinal) ||
                 line.TrimStart().StartsWith("at InfiniteGPU.", StringComparison.Ordinal)))
                Console.Error.WriteLine(line);
        }
    }

    private ProcessStartInfo CreateProcess(Adapter? adapter)
    {
        var info = new ProcessStartInfo(_binary)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(_binary)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add("participate");
        void Option(string key, object value)
        {
            info.ArgumentList.Add("--" + key);
            info.ArgumentList.Add(Convert.ToString(value, CultureInfo.InvariantCulture)!);
        }
        Option("parent", Environment.ProcessId);
        Option("Compute:MemoryCeilingMiB", _budget.MemoryMiB);
        Option("Compute:WeightCacheMiB", _budget.CacheMiB);
        Option("Compute:Threads", _budget.Threads);
        if (adapter != null)
        {
            Option("Compute:ProjectionDevice", _limits.ProjectionDevice);
            Option("Compute:DirectXLuid", adapter.Luid);
            Option("Compute:DirectXMiB", adapter.BudgetMiB);
        }
        else Option("Compute:ProjectionDevice", "cpu");
        Option("Compute:ContextTokens", _limits.ContextTokens);
        Option("Compute:StorageHost", _storage);
        Option("Compute:DirectConnections", _limits.DirectConnections);
        if (_limits.DirectConnections)
            for (int i = 0; i < _limits.StunServers.Length; i++) Option($"Compute:StunServers:{i}", _limits.StunServers[i]);
        Option("cache", _cache);
        WorkerEnvironment.Configure(info, training: false);
        info.Environment["OMP_NUM_THREADS"] = _budget.Threads.ToString(CultureInfo.InvariantCulture);
        info.Environment["MKL_NUM_THREADS"] = info.Environment["OMP_NUM_THREADS"];
        info.Environment["TOKENIZERS_PARALLELISM"] = "false";
        if (_diagnostics) info.Environment["INFINITEGPU_LOCAL_DEBUG"] = "1";
        return info;
    }
}
