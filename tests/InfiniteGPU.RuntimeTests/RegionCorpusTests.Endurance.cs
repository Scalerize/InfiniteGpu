using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Testing;
using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionCorpusTests
{
    private sealed record Footprint(long PrivateBytes, long WorkingSetBytes, int Handles,
        long ManagedBytes, long HeapBytes, long FragmentedBytes);

    private const string Destination = "INFINITEGPU_ENDURANCE_DIRECTORY";

    private sealed class EnduranceFactAttribute : FactAttribute
    {
        public EnduranceFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Destination)))
                Skip = "Opt into the persistent CPU session with Measure-Regions.ps1 -EnduranceMinutes.";
        }
    }

    [EnduranceFact]
    public Task EnduranceWhenRequested()
    {
        var path = Environment.GetEnvironmentVariable(Destination) ?? throw new InvalidOperationException();
        int minutes = int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_ENDURANCE_MINUTES") ?? "20",
            System.Globalization.CultureInfo.InvariantCulture);
        return EnduranceAsync(path, minutes, CancellationToken.None);
    }

    // One session and one verified compiled program. A delay follows each call, so a busy host cannot cause a burst.
    internal static async Task EnduranceAsync(string directory, int minutes, CancellationToken cancellation)
    {
        if (minutes is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(minutes));
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("Choose an empty endurance directory.");
        Directory.CreateDirectory(directory);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(minutes + 5));
        var ct = deadline.Token;
        var fixture = Fixtures().Single(f => f.Name == $"matmul-{MatrixCalibration.Dimension}");
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 1, 32 << 20);
        var planner = RegionCalibration.Measure([new RegionHardware(session, 64 << 20)], Automatic, ct,
            fixture.Program, scheduledExecutions: minutes * 60).CreatePlanner();
        session.Trim();
        if (!session.CanRetain(fixture.Program, ct)) throw new InvalidDataException("Expected a cacheable program.");
        RunOnce();
        for (int i = 0; i < 8; i++) RunOnce();
        using var process = Process.GetCurrentProcess();
        string log = Path.Combine(directory, "minutes.jsonl");
        await File.WriteAllTextAsync(log, "", ct);
        await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        _ = JsonSerializer.Serialize(Snapshot(), JsonSerializerOptions.Web);
        _ = ProcessIo.Capture();
        var baselineHits = session.CacheHits;
        var steady = Collected();
        var before = steady.PrivateBytes;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        int[] gc = [.. Enumerable.Range(0, GC.MaxGeneration + 1).Select(GC.CollectionCount)];
        var cpu = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var total = 0;
        var greatestGap = 0d;
        long reads = 0, writes = 0;
        bool counters = true;
        double previous = 0;
        for (int block = 1; block <= minutes; block++)
        {
            var samples = new double[60];
            var io = ProcessIo.Capture();
            for (int i = 0; i < samples.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                double now = watch.Elapsed.TotalSeconds;
                greatestGap = Math.Max(greatestGap, now - previous);
                previous = now;
                samples[i] = RunOnce();
                total++;
                if (session.CachedPrograms != 1 || session.CacheHits - baselineHits != total)
                    throw new InvalidDataException($"Lost the sole compiled program at call {total}.");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            if (ProcessIo.Since(io) is { } traffic)
            {
                reads = checked(reads + (long)traffic.ReadBytes);
                writes = checked(writes + (long)traffic.WrittenBytes);
            }
            else counters = false;
            process.Refresh();
            var progress = new
            {
                block, calls = total, seconds = watch.Elapsed.TotalSeconds, longestGapSeconds = greatestGap,
                checkedValues = (long)total * fixture.Expected[0].Length / sizeof(float),
                elapsedMs = Distribution.Measure(samples), gc = Collections(), managedBytes = GC.GetTotalMemory(false),
                privateBytes = process.PrivateMemorySize64, workingSetBytes = process.WorkingSet64, handles = process.HandleCount,
                peakResidentBytes = process.PeakWorkingSet64, cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
                cachedPrograms = session.CachedPrograms, cacheHits = session.CacheHits - baselineHits
            };
            await File.AppendAllTextAsync(log, JsonSerializer.Serialize(progress, JsonSerializerOptions.Web) + "\n", ct);
        }

        // Guard against early wakeups on hosts with coarse timer resolution.
        while (watch.Elapsed < TimeSpan.FromMinutes(minutes)) await Task.Delay(50, ct);
        var uncollected = Snapshot();
        int[] gcBeforeFinalCollection = Collections();
        var final = Collected();
        long after = final.PrivateBytes;
        bool investigateMemory = after - before > Math.Max(before * .20, 64L << 20);
        var elapsed = watch.Elapsed.TotalSeconds;
        var hits = session.CacheHits - baselineHits;
        int[] gcIncludingFinalCollection = Collections();
        session.Trim();
        if (session.CachedPrograms != 0) throw new InvalidDataException("Trim retained a compiled program.");
        var report = new
        {
            minutes, seconds = elapsed, cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            name = fixture.Name, warmups = 8, calls = total, threads = 1, precision = "FP32",
            processor = session.Target, runtime = typeof(OrtEnv).Assembly.GetName().Version?.ToString(),
            framework = RuntimeInformation.FrameworkDescription, energyJoules = (double?)null, localOnly = true,
            networkBytes = 0, billedUsd = 0m, longestGapSeconds = greatestGap,
            gcBeforeFinalCollection, gcIncludingFinalCollection, privateStart = before, privateEnd = after, investigateMemory,
            steady, uncollected, final, released = Collected(),
            privateGrowth = final.PrivateBytes - steady.PrivateBytes,
            workingSetGrowth = final.WorkingSetBytes - steady.WorkingSetBytes,
            managedGrowth = final.ManagedBytes - steady.ManagedBytes,
            handleGrowth = final.Handles - steady.Handles,
            peakResidentBytes = process.PeakWorkingSet64,
            allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated,
            processIo = counters ? new { readBytes = reads, writtenBytes = writes } : null,
            cacheHits = hits, cacheLimitBytes = 32 << 20, cacheLimitPrograms = 1, afterTrim = session.CachedPrograms,
            program = Fingerprint(RegionModel.Compile(fixture.Program, ct)), inputs = fixture.Inputs.Select(Fingerprint),
            outputs = fixture.Expected.Select(Fingerprint), minutesSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(log)))
        };
        ct.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(Path.Combine(directory, "endurance.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), ct);

        Footprint Collected()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return Snapshot();
        }

        Footprint Snapshot()
        {
            process.Refresh();
            var info = GC.GetGCMemoryInfo();
            return new(process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount,
                GC.GetTotalMemory(false), info.HeapSizeBytes, info.FragmentedBytes);
        }

        int[] Collections() => Enumerable.Range(0, gc.Length).Select(i => GC.CollectionCount(i) - gc[i]).ToArray();

        double RunOnce()
        {
            var started = Stopwatch.GetTimestamp();
            var result = planner.Execute(fixture.Program, fixture.Inputs, Automatic, ct);
            double duration = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var attempt = result.Attempts.Single();
            if (attempt.Outcome != RegionOutcome.Executed || attempt.Observed != session.Target ||
                attempt.Planned != session.Target || attempt.StepCount != fixture.Program.Steps.Length ||
                !result.Tensors.Single().AsSpan().SequenceEqual(fixture.Expected.Single()))
                throw new InvalidDataException("Endurance placement or tensor mismatch.");
            return duration;
        }
    }
}
