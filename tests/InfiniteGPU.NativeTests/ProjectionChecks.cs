using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static class ProjectionChecks
{
    private const long MiB = 1 << 20;

    internal static void Run(string snapshot, string task, string input, int memoryMiB, int stages,
        string? media, string? export)
    {
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(snapshot, "config.json")));
        var archive = new SafeTensorArchive(snapshot);
        var schema = TensorSchema.Bind(description.RootElement, archive.Tensors);
        if (!schema.Program.Supports(task)) throw new InvalidDataException(TensorProgram.WrongTask);
        var files = new DirectoryInfo(snapshot).GetFiles().Where(f => f.Extension is ".json" or ".txt" or ".model").ToArray();
        var layout = schema.Network.Measure(archive.Tensors, files.Sum(f => f.Length)).WithAllocationMargin(15);
        var net = layout.Network;
        var limits = new PipelineRuntimeLimits();
        var inputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(input)!;
        long sourceBytes = media == null ? 0 : new FileInfo(media).Length;
        int sequence = media != null ? net.Positions : Encoding.UTF8.GetByteCount(input) + 2;
        var workspace = PipelinePlanner.EstimateWorkspace(layout, sequence, limits.SpeechWindowCharacters,
            limits.SpeechFrameTile, sourceBytes);
        var metadata = files.Select(f => new PipelineFile(f.Name, f.Name, f.Length, null)).ToArray();
        long vocabulary = new PipelineBundle("test/checkpoint", RepositoryFixture.Revision, task, "", "", metadata)
            .VocabularyBytes * 16;
        for (int i = 0; i < net.Blocks; i++)
            if (net.UsesTokenizer(new(i, 1))) workspace[i] += vocabulary;
        var pcs = Enumerable.Range(0, stages).Select(_ => new PipelineDevice(Guid.NewGuid(), memoryMiB * MiB,
            64L << 30, 20, 200, 1, false)).ToArray();
        var planner = new DevicePlanner(layout, 256 * MiB, workspace, pcs, 0, sourceBytes);
        var plan = planner.PlanWithStreaming(0, stages, stages, 1);
        var parts = plan.Select(p => new PipelineStage(p.Stage.Range.Start, p.Stage.Range.Count,
            p.Stage.MemoryBytes, p.Stage.DownloadBytes) { StreamFromBytes = p.StreamFromBytes }).ToArray();
        foreach (var part in parts)
            Console.WriteLine($"[{part.First},{part.First + part.Count}) RAM {part.MemoryBytes / (double)MiB:F1} MiB, " +
                $"disk {part.DownloadBytes / (double)MiB:F1} MiB, stream from {part.StreamFromBytes}.");
        if (parts.All(p => p.StreamFromBytes == 0)) throw new InvalidOperationException("The ordinary plan fits.");
        var job = new PipelineJob("test/checkpoint", RepositoryFixture.Revision, task, archive.Tensors.Sum(t => t.Length),
            [], [], 4, PipelineBundle.Runtime, limits);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-ProjectionCheck-");
        try
        {
            if (media != null)
                File.Copy(media, Path.Combine(temp.FullName, Path.GetExtension(media) == ".wav" ? "input.audio" : "input.image"));
            var reference = Execute(new(job, inputs), new(0, net.Blocks), "reference", false);
            Console.WriteLine($"Resident reference {reference.Seconds:F3}s.");
            var result = reference;
            for (int i = 0; i < parts.Length; i++)
            {
                var request = new PipelineParameters(job, inputs, parts.Length == 1 ? null : new(parts, i))
                    { StreamFromBytes = parts.Length == 1 ? parts[0].StreamFromBytes : 0 };
                result = Execute(request, plan[i].Stage.Range, $"part-{i}", i == 0 && export != null);
                Console.WriteLine($"Stage {i} {result.Seconds:F3}s.");
                if (i + 1 < parts.Length)
                    File.Move(Path.Combine(temp.FullName, "result.bin"), Path.Combine(temp.FullName, "input.activation"), true);
            }
            if (reference.Text != result.Text || reference.Format != result.Format ||
                reference.InputUnits != result.InputUnits || reference.OutputUnits != result.OutputUnits)
                throw new InvalidDataException("Streamed result differs from the resident reference.");
            double error = Difference(reference.Json ?? default, result.Json ?? default);
            if (!double.IsFinite(error) || error > 1e-4) throw new InvalidDataException($"Numeric error {error}.");
            Console.WriteLine($"PASS {task}, {parts.Length} stages, maximum absolute error {error:G5}.");
        }
        finally { temp.Delete(true); }

        PipelineReply Execute(PipelineParameters parameters, LayerRange range, string name, bool save)
        {
            var folder = save ? Directory.CreateDirectory(Path.Combine(export!, "model")) : temp.CreateSubdirectory(name);
            LocalCheckpoint.Materialize(archive, net, range, snapshot, folder.FullName);
            if (schema.ResolvedConfig != null)
                File.WriteAllBytes(Path.Combine(folder.FullName, "config.json"), schema.ResolvedConfig);
            var payload = JsonSerializer.SerializeToUtf8Bytes(new PipelineRequest(1, parameters), JsonSerializerOptions.Web);
            var request = JsonSerializer.Deserialize<PipelineRequest>(payload, JsonSerializerOptions.Web)!;
            var reply = PipelineRunner.RunModel(temp.FullName, folder.FullName, request.Parameters, limits, 1, default);
            if (!reply.Ok) throw new InvalidDataException(reply.Error);
            if (save)
            {
                if (media != null) throw new InvalidOperationException("Export requires a text test.");
                OfflineStageReference.Save(temp.FullName, request, reply, export);
            }
            return reply;
        }
    }

    internal static double Difference(JsonElement expected, JsonElement actual)
    {
        if (expected.ValueKind != actual.ValueKind) return double.PositiveInfinity;
        return expected.ValueKind switch
        {
            JsonValueKind.Undefined => 0,
            JsonValueKind.Number => Math.Abs(expected.GetDouble() - actual.GetDouble()),
            JsonValueKind.Array when expected.GetArrayLength() == actual.GetArrayLength() =>
                expected.EnumerateArray().Zip(actual.EnumerateArray(), Difference).DefaultIfEmpty().Max(),
            JsonValueKind.Object when expected.EnumerateObject().Count() == actual.EnumerateObject().Count() =>
                expected.EnumerateObject().Select(p => Difference(p.Value, actual.GetProperty(p.Name))).DefaultIfEmpty().Max(),
            _ => JsonElement.DeepEquals(expected, actual) ? 0 : double.PositiveInfinity
        };
    }
}
