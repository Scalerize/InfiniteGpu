using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.AmdTests;

internal static class Program
{
    private const int Warmups = 2;
    private const int Samples = 9;
    private const float Tolerance = 0.0001f;
    private const string ResultName = "Resultat-AMD-ONNX.json";

    private static int Main(string[] args)
    {
        bool anyGpu = args.Contains("--any-gpu", StringComparer.Ordinal);
        string directory = AppContext.BaseDirectory;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--any-gpu") continue;
            if (args[i] == "--output-dir" && ++i < args.Length && Directory.Exists(args[i])) directory = args[i];
            else
            {
                Console.Error.WriteLine("InfiniteGPU.AmdTests.exe [--any-gpu] [--output-dir dossier_existant]");
                return 2;
            }
        }

        var report = new Dictionary<string, object?>
        {
            ["schema"] = 1, ["success"] = false, ["requireAmd"] = !anyGpu,
            ["test"] = "ONNX FP32 synthetic FFN [512,384] x [384,1536], ReLU, projection, residual",
            ["warmups"] = Warmups, ["samples"] = Samples, ["tolerance"] = Tolerance,
            ["cpuFallbackDisabled"] = true
        };
        bool success = false;
        try
        {
            Console.WriteLine("InfiniteGPU | Validation locale ONNX DirectML");
            OrtEnv.Instance().DisableTelemetryEvents();
            report["onnxRuntime"] = OrtEnv.Instance().GetVersionString();
            report["stage"] = "discovery";
            var candidates = WindowsAdapter.Enumerate(-2).Where(a => anyGpu || a.Info.Vendor == "AMD").ToArray();
            report["candidateCount"] = candidates.Length;
            if (ChooseAdapter(candidates) is { } adapter)
            {
                Console.WriteLine($"GPU : {adapter.Info.Name}");
                report["gpuName"] = adapter.Info.Name;
                report["gpuVendor"] = adapter.Info.Vendor;
                report["localBudgetGiB"] = adapter.Info.BudgetGb;
                report["calibrationGflops"] = adapter.Info.Gflops;
                success = Verify(adapter, report);
            }
            else report["reason"] = candidates.Length != 0 ? "directml_calibration_failed" :
                anyGpu ? "no_physical_adapter" : "no_amd_adapter";
        }
        catch (Exception ex)
        {
            // Messages and stack traces can reveal local paths. Persist only the error category.
            report["reason"] = ex.GetType().Name;
        }

        report["success"] = success;
        report["peakWorkingSetMiB"] = Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / 1048576d, 1);
        try
        {
            string target = Path.Combine(directory, ResultName);
            string staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions
                {
                    WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                }));
                File.Move(staging, target, true);
            }
            finally { File.Delete(staging); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Impossible d’enregistrer le rapport dans ce dossier.");
            return 3;
        }
        Console.WriteLine(success ? $"VALIDÉ | {ResultName}" : $"ÉCHEC | {report.GetValueOrDefault("reason")} | {ResultName}");
        return success ? 0 : 1;
    }

    private static AdapterSnapshot? ChooseAdapter(IEnumerable<AdapterSnapshot> candidates) =>
        candidates
            .Select(a => a with { Info = a.Info with { Gflops = ComputeCalibration.Measure(a.Index, default, a.VendorId) } })
            .Where(a => a.Info.Gflops is > 0 and < double.PositiveInfinity)
            .OrderByDescending(a => a.Info.AvailableGb is > 0)
            .ThenByDescending(a => a.Info.Gflops).ThenByDescending(a => a.Info.AvailableGb)
            .ThenBy(a => a.Index).FirstOrDefault();

    private static bool Verify(AdapterSnapshot adapter, Dictionary<string, object?> report)
    {
        var model = SyntheticBlock.Model();
        var input = SyntheticBlock.Inputs();
        report["modelSha256"] = Convert.ToHexString(SHA256.HashData(model));
        report["stage"] = "profile";
        // An isolated MatMul proves placement even if the FFN is fused by the GPU driver.
        var matmul = Placement.Trace(adapter, InferenceDevices.ProbeModel(SyntheticBlock.Width),
            [NamedOnnxValue.CreateFromTensor("x", new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(
                Enumerable.Repeat(0.125f, SyntheticBlock.Width * SyntheticBlock.Width).ToArray(),
                [SyntheticBlock.Width, SyntheticBlock.Width]))]);
        report["matMul"] = matmul;
        var block = Placement.Trace(adapter, model, input);
        report["feedForward"] = block;
        if (!Verified(matmul) || !Verified(block))
        {
            report["reason"] = "unverified_execution_provider";
            return false;
        }

        report["stage"] = "cpu";
        var expected = new float[SyntheticBlock.Rows * SyntheticBlock.Width];
        Measurements cpuMetrics;
        using (var cpu = InferenceDevices.CreateCpu(model))
            cpuMetrics = Measure(cpu, input, expected, true);
        report["cpu"] = cpuMetrics;
        report["stage"] = "directml";
        using var options = Placement.Options(adapter);
        using var gpu = new InferenceSession(model, options);
        var metrics = Measure(gpu, input, expected, false);
        report["directMl"] = metrics;
        report["valuesCheckedPerRun"] = expected.Length;
        report["cpuOverGpu"] = cpuMetrics.MedianMs / metrics.MedianMs;
        Console.WriteLine($"CPU {cpuMetrics.MedianMs:F3} ms | DirectML {metrics.MedianMs:F3} ms | {expected.Length} valeurs");
        if (!InferenceDevices.HasGpuPlacement(gpu, adapter.VendorId) || WindowsAdapter.Read(adapter) == null)
            report["reason"] = "device_changed";
        else if (metrics.MaxAbsoluteError > Tolerance || cpuMetrics.MaxAbsoluteError > Tolerance)
            report["reason"] = "numeric_mismatch";
        else
        {
            report["stage"] = "verified";
            return true;
        }
        return false;
    }

    private static bool Verified(Placement p) =>
        p is { VerifiedAdapter: true, DirectMlEvents: > 0, CpuEvents: 0, OtherEvents: 0 };

    private sealed record Measurements(double MedianMs, double P95Ms, float MaxAbsoluteError);

    private static Measurements Measure(InferenceSession session, NamedOnnxValue[] input, float[] expected, bool reference)
    {
        var durations = new double[Samples];
        float max = 0;
        for (int i = -Warmups; i < Samples; i++)
        {
            long start = Stopwatch.GetTimestamp();
            using var result = session.Run(input);
            var output = result.Single().AsTensor<float>();
            if (!output.Dimensions.SequenceEqual([SyntheticBlock.Rows, SyntheticBlock.Width])) throw new InvalidDataException();
            var values = output.ToArray();
            if (i >= 0) durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (reference && i == -Warmups) values.CopyTo(expected, 0);
            for (int j = 0; j < values.Length; j++)
            {
                if (!float.IsFinite(values[j])) throw new InvalidDataException();
                max = Math.Max(max, MathF.Abs(expected[j] - values[j]));
            }
        }
        Array.Sort(durations);
        return new(durations[Samples / 2], durations[(int)Math.Ceiling(Samples * 0.95) - 1], max);
    }
}
