using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Pipelines;

/// <summary>Pin a decoder reference to the standard matrix path. The source recording is
/// read-only. Replaying the adaptive request against the same digest remains a separate test.</summary>
internal static class LiToCalibration
{
    internal static void Record(string directory, int index, string destination)
    {
        var (work, model, original, limits, plan, spatial) = SpatialCapture.Open(directory, index);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new ArgumentException("Expected a fresh reference path.");
        if (plan.First < spatial.DecoderStart || plan.First + plan.Count != spatial.Blocks ||
            original.Parameters.Pipeline.Pipeline != "image-to-3d" || original.Parameters.Partition?.Join != null)
            throw new InvalidDataException("A terminal geometry stage is required.");
        var partition = original.Parameters.Partition!;
        var stages = partition.Stages.ToArray();
        stages[index] = plan with { MatrixWorkspaceBytes = 0 };
        var parameters = original.Parameters with
        {
            MatrixWorkspaceBytes = 0,
            Partition = partition with { Stages = stages }
        };
        var request = original with { Parameters = parameters };
        var target = Directory.CreateDirectory(destination);
        string Local(string name) => Path.Combine(target.FullName, name);
        File.Copy(Path.Combine(work, "input.activation"), Local("input.activation"));
        File.WriteAllBytes(Local("request.json"), JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web));
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        var result = PipelineRunner.RunModel(target.FullName, model, parameters, limits, request.Threads, default);
        var elapsed = Stopwatch.GetElapsedTime(start);
        process.Refresh();
        if (result.Format != "ply" || process.PeakPagedMemorySize64 > plan.MemoryBytes)
            throw new InvalidDataException("Invalid output or peak memory.");
        Console.WriteLine($"Standard GEMM, stage {index}, {request.Threads} threads, {elapsed.TotalSeconds:F3}s, " +
            $"CPU {(process.TotalProcessorTime - cpu).TotalSeconds:F3}s, peak commit {process.PeakPagedMemorySize64 / 1048576d:F1} MiB.");
        TransferAudit.ValidatePly(Local("result.bin"), spatial.Decoder, limits.MaxOutputMiB, default);
        using var ply = File.OpenRead(Local("result.bin"));
        var hash = SHA256.HashData(ply);
        File.WriteAllBytes(Local("expected.ply.sha256"), hash);
        var adaptive = target.CreateSubdirectory("adaptive");
        foreach (var name in new[] { "input.activation", "result.bin", "expected.ply.sha256" })
            File.Copy(Local(name), Path.Combine(adaptive.FullName, name));
        File.Copy(Path.Combine(work, "request.json"), Path.Combine(adaptive.FullName, "request.json"));
        Console.WriteLine($"PASS {ply.Length} B PLY, SHA-256 {Convert.ToHexString(hash)}.");
    }
}
