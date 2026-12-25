using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class PatchVideoChecks
{
    // Diagnostic only. The original reservations apply to the exported tile.
    // A changed tile needs a fresh placement before an isolated deployment.
    private static async Task RetileAsync(string root, int tile, int threads, CancellationToken ct)
    {
        if (tile < 1 || threads < 1 || threads > Environment.ProcessorCount) throw new ArgumentOutOfRangeException();
        var target = Directory.CreateTempSubdirectory("InfiniteGPU-VideoRetile-");
        try
        {
            double elapsed = 0;
            int previous = 0;
            string? result = null;
            for (int i = 0; ; ++i)
            {
                var stage = Path.Combine(root, $"stage-{i}-0");
                var request = ReadRequest(stage);
                var job = request.Parameters.Pipeline;
                var plan = request.Parameters.Partition;
                if (plan == null || plan.Index != i || i >= plan.Stages.Length || plan.Stages[i].First != previous ||
                    plan.Stages[i].Count <= 0 || job.Pipeline != "video-feature-extraction" || job.Limits == null)
                    throw new InvalidDataException("Expected contiguous video feature stages.");
                var limits = job.Limits with { PrefillChunkTokens = tile };
                var parameters = request.Parameters with { Pipeline = job with { Limits = limits } };
                string path = target.CreateSubdirectory($"stage-{i}").FullName;
                if (result == null) File.Copy(Path.Combine(stage, "input.video"), Path.Combine(path, "input.video"));
                else File.Move(result, Path.Combine(path, "input.activation"));
                var output = PipelineRunner.RunModel(path, Path.Combine(root, $"weights-stage-{i}"),
                    parameters, limits, threads, ct);
                bool last = i + 1 == plan.Stages.Length;
                if (!output.Ok || output.Format != (last ? "json" : "igpa"))
                    throw new InvalidDataException("Unexpected replay output.");
                result = Path.Combine(path, "result.bin");
                elapsed += output.Seconds;
                int end = checked(previous + plan.Stages[i].Count);
                string reference = Path.Combine(stage, last ? "result.bin" : "expected.activation");
                using var first = File.OpenRead(reference);
                using var second = File.OpenRead(result);
                bool equal = SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
                Console.WriteLine($"[{previous},{end}) tile {tile}, {threads} CPU threads, {output.Seconds:F3}s, " +
                    $"byte-identical to tile {job.Limits.PrefillChunkTokens}: {equal}.");
                previous = end;
                if (!last) continue;
                if (!equal) await CompareFeaturesAsync(reference, result, ct);
                Console.WriteLine($"PASS {i + 1} video stages, {elapsed:F3}s native compute.");
                break;
            }
        }
        finally { target.Delete(true); }
    }

    private static PipelineRequest ReadRequest(string directory) =>
        JsonSerializer.Deserialize<PipelineRequest>(File.ReadAllBytes(Path.Combine(directory, "request.json")),
            JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing video request.");
}
