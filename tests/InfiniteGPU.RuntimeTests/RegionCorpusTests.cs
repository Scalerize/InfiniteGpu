using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.TestHost;
using InfiniteGPU.Testing;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

/// <summary>Deterministic, local FP32 corpus. The longer timing run is opt-in and never uses an account.</summary>
public sealed partial class RegionCorpusTests
{
    private sealed record Workload(string Name, string[] Sources, Region Program, byte[][] Inputs, byte[][] Expected);
    private static readonly ExecutionPolicy Automatic = new(null, true);

    [Fact]
    public void ReproducibleInputsResultsAndPlacement()
    {
        string? directory = Environment.GetEnvironmentVariable("INFINITEGPU_REGION_METRICS");
        if (directory != null)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "process-id.txt"),
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }

        int iterations = directory == null ? 1 :
            int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_REGION_PASSES") ?? "101",
                CultureInfo.InvariantCulture);
        if (directory != null && iterations is < 101 or > 10001)
            throw new InvalidDataException("Expected 101 to 10001 samples.");
        int scheduledExecutions = directory != null &&
            Environment.GetEnvironmentVariable("INFINITEGPU_REGION_HORIZON") is { } horizon
                ? int.Parse(horizon, CultureInfo.InvariantCulture) : iterations;
        if (scheduledExecutions is < 1 or > 10001)
            throw new InvalidDataException("Expected a schedule of 1 to 10001 calls.");
        var backends = RegionBackends.ForTests();
        var reports = new List<object>();
        foreach (var workload in Fixtures())
        {
            var report = Exercise(workload, backends, iterations, scheduledExecutions);
            reports.Add(report);
        }

        if (directory == null) return;
        var results = new
        {
            schema = 1, framework = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            runtime = typeof(OrtEnv).Assembly.GetName().Version?.ToString(),
            sources = new { onnx = "1.21.0", opset = 18, pytorch = "2.10.0" },
            processorThreads = 1, concurrency = 1, precision = "FP32", iterations, scheduledExecutions,
            warmups = 8, providers = backends.Select(engine => engine.Target),
            localOnly = true, networkBytes = 0, billedUsd = 0m,
            energyJoules = (double?)null, reports
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };
        File.WriteAllText(Path.Combine(directory, "regions.json"), JsonSerializer.Serialize(results, options));
    }

    private static IEnumerable<Workload> Fixtures()
    {
        foreach ((int height, int width) in new[] { (4, 5), (64, 65) })
        {
            var graphs = ConvolutionPlacementTests.Imports(1, height, width, bias: true, same: false).ToArray();
            Assert.Equal(3, graphs.Length);
            var (data, expected) = ConvolutionPlacementTests.Reference(1, height, width, bias: true, same: false);
            var activated = Array.ConvertAll(expected, x => Math.Max(x, 0));
            var canonical = RegionModel.Compile(graphs[0].Graph, default);
            foreach (var (_, graph) in graphs) Assert.Equal(canonical, RegionModel.Compile(graph, default));
            yield return new($"conv-relu-{height}x{width}", graphs.Select(x => x.Source).ToArray(),
                graphs[0].Graph, data, [AsBytes(expected), AsBytes(activated)]);
        }

        foreach (int side in new[] { 32, MatrixCalibration.Dimension })
        {
            var matrix = new Region([new(ScalarType.Float32, [side, side])],
                [new(new TensorOperation(OperationKind.MatMul), [0, 0])], [1], 8 * side * side);
            byte[] input = AsBytes(Enumerable.Repeat(.125f, side * side).ToArray());
            byte[] expected = AsBytes(Enumerable.Repeat(side / 64f, side * side).ToArray());
            yield return new($"matmul-{side}", ["MatMul"], matrix, [input], [expected]);
        }
    }

    private static object Exercise(Workload workload, OrtRegionBackend[] engines, int iterations, int scheduledExecutions)
    {
        var policies = engines.Select(e => new ExecutionPolicy(e.Target.Processor, true)).Append(Automatic).ToArray();
        var trials = new List<Trial>();
        try
        {
            foreach (var policy in policies)
                trials.Add(new Trial(workload, engines, policy, iterations, scheduledExecutions));

            foreach (var trial in trials) trial.Run(-1);
            if (iterations > 1)
                for (int i = 0; i < 8; i++)
                    foreach (var trial in trials) trial.Run(-2);

            using var process = Process.GetCurrentProcess();
            if (iterations > 1) GC.Collect();
            process.Refresh();
            long before = process.PrivateMemorySize64;
            int[] gc = [.. Enumerable.Range(0, GC.MaxGeneration + 1).Select(GC.CollectionCount)];
            var io = iterations > 1 ? ProcessIo.Capture() : null;
            for (int i = 0; i < iterations; i++)
                for (int j = 0; j < trials.Count; j++)
                    trials[(i + j) % trials.Count].Run(i);
            var processIo = ProcessIo.Since(io);
            for (int i = 0; i < gc.Length; i++) gc[i] = GC.CollectionCount(i) - gc[i];
            if (iterations > 1) GC.Collect();
            process.Refresh();
            long after = process.PrivateMemorySize64;
            var results = trials.Select(t => t.Report()).ToArray();
            var best = results.Where(m => m.Policy != "Auto").MinBy(m => m.ElapsedMs.P50)!;
            var auto = results.Single(m => m.Policy == "Auto");
            bool slower = auto.ElapsedMs.P50 > best.ElapsedMs.P50 + Math.Max(.25, best.ElapsedMs.P50 * .1)
                || auto.ElapsedMs.P95 > best.ElapsedMs.P95 + Math.Max(1, best.ElapsedMs.P95 * .2);
            return new
            {
                workload.Name, workload.Sources, program = Fingerprint(RegionModel.Compile(workload.Program, default)),
                inputs = workload.Inputs.Select(Fingerprint), outputs = workload.Expected.Select(Fingerprint),
                gc, processIo, privateStart = before, privateEnd = after, peakResidentBytes = process.PeakWorkingSet64,
                investigateMemory = after - before > Math.Max(before * .20, 64L << 20),
                fastest = best.Policy, investigatePlacement = slower, measurements = results
            };
        }
        finally { foreach (var trial in trials) trial.Dispose(); }
    }

    private static byte[] AsBytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static object Fingerprint(byte[] bytes) =>
        new { bytes = bytes.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
}
