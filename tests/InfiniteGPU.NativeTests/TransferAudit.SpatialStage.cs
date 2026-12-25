using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class TransferAudit
{
    private sealed partial class SpatialAudit
    {
        private sealed record Receipt(int Index, string Input, string Output, string Configuration, string Weights,
            long Bytes, double Seconds);

        /// <summary>A completed stage becomes visible only after its result, request and model
        /// digests are durable. An interrupted attempt never changes an earlier stage.</summary>
        internal async Task ExportAsync(SpatialRun run, CancellationToken ct)
        {
            var weights = bundle.Index!.Select(t => t with { File = _sources[t.File].Remote }).ToArray();
            long headers = observer.Validate(weights, [], _sources.Values);
            var plan = Plan(run);
            string root = Directory.CreateDirectory(run.Destination).FullName;
            using var lease = File.Open(Path.Combine(root, ".run-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Match(Path.Combine(root, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(plan, JsonSerializerOptions.Web), run.Resume);
            var whole = new LayerRange(0, _network.Blocks);
            var remaining = weights.Where(t => _network.Includes(t.Name, whole)).ToDictionary(t => t.Name, StringComparer.Ordinal);
            Console.WriteLine($"Inspection {headers} B, {remaining.Count} selected tensors, {remaining.Values.Sum(t => t.Length)} B.");
            string input = run.Image, digest = plan.ImageSha256;
            int executed = 0, reused = 0;
            double seconds = 0;
            long transfers = 0;
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < plan.Stages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                bool last = i + 1 == plan.Stages.Length;
                var stage = plan.Stages[i];
                var range = new LayerRange(stage.First, stage.Count);
                var assigned = weights.Where(t => _network.Includes(t.Name, range)).ToArray();
                long bytes = assigned.Sum(t => t.Length);
                if (bytes <= 0 || bytes + _layout.MetadataBytes != stage.DownloadBytes ||
                    assigned.Any(t => !remaining.Remove(t.Name))) throw new InvalidDataException("Invalid ownership of stage weights.");
                var parameters = new PipelineParameters(plan.Job, [], new PipelinePartition(plan.Stages, i));
                var request = new PipelineRequest(plan.Threads, parameters);
                string stageRoot = Path.Combine(root, $"stage-{i}-0");
                string model = Path.Combine(root, $"weights-stage-{i}");
                string source = i == 0 ? "input.image" : "input.activation";
                string result = last ? "result.bin" : "expected.activation";
                Receipt receipt;
                if (run.Resume && Directory.Exists(stageRoot))
                {
                    if (executed != 0) throw new InvalidDataException("Non-contiguous spatial replay prefix.");
                    receipt = VerifyStage(stageRoot, model, source, result, request, i, digest, ct);
                    ++reused;
                    Console.WriteLine($"Verified prior stage {i} [{range.Start},{range.End}), {receipt.Bytes} B, {receipt.Seconds:F3}s.");
                }
                else
                {
                    if (executed == run.Take)
                    {
                        Console.WriteLine($"Paused before stage {i}. Pass --resume to continue with the same plan.");
                        return;
                    }
                    if (Directory.Exists(stageRoot)) throw new IOException("Stage destination already exists.");
                    if (Directory.Exists(model))
                    {
                        if (!run.Resume) throw new IOException("Model destination already exists.");
                        // A prior attempt may have stopped between the two directory renames.
                        Directory.Move(model, Path.Combine(root, $".interrupted-weights-{i}-{Guid.NewGuid():N}"));
                    }
                    int pc = plan.Worker[i];
                    Console.WriteLine($"Stage {i} [{range.Start},{range.End}) worker {pc + 1}, " +
                        $"{stage.MemoryBytes / (double)MiB:F2}/{plan.Capacities[pc]} MiB, " +
                        $"{bytes} B weights, streamed from {stage.StreamFromBytes} B.");
                    string pending = Directory.CreateDirectory(Path.Combine(root, $".pending-{i}-{Guid.NewGuid():N}")).FullName;
                    var folder = Directory.CreateDirectory(Path.Combine(pending, "model"));
                    long downloaded = await StageAsync(folder, range, weights, assigned, false, ct);
                    if (downloaded < bytes) throw new InvalidDataException("Incomplete weight transfer.");
                    string copy = Path.Combine(pending, source);
                    File.Copy(input, copy);
                    if (Digest(copy) != digest) throw new InvalidDataException("Input changed during staging.");
                    if (run.References != null)
                    {
                        // Precompute only the missing cut points of a new partition from
                        // an earlier capture. An isolated worker must verify each result.
                        string reference = Path.Combine(run.References, last ? "result.ply" : $"{range.End}.activation");
                        if (last)
                        {
                            CheckPly(reference, plan.Job.Limits!.MaxOutputMiB, ct);
                            File.WriteAllBytes(Path.Combine(pending, "expected.ply.sha256"), Convert.FromHexString(Digest(reference)));
                        }
                        else
                        {
                            long bound = _network.Spatial!.TransferBytes(range.End - 1, plan.Job.Limits!.MaxOutputMiB);
                            using var frame = File.OpenRead(reference);
                            ActivationStream.ValidateHeader(frame, range.End, Math.Min(bound, plan.Job.Limits.MaxActivationMiB * MiB));
                            File.Copy(reference, Path.Combine(pending, result));
                            input = Path.Combine(stageRoot, result);
                            digest = Digest(reference);
                            transfers = checked(transfers + frame.Length);
                        }
                        File.WriteAllBytes(Path.Combine(pending, "request.json"),
                            JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web));
                        Directory.Move(folder.FullName, model);
                        Directory.Move(pending, stageRoot);
                        Console.WriteLine($"Prepared stage {i}, {downloaded} B verified source traffic.");
                        continue;
                    }
                    var reply = PipelineRunner.Run(pending, request, ct);
                    if (!reply.Ok || reply.Format != (last ? "ply" : "igpa"))
                        throw new InvalidDataException("Unexpected geometry worker response.");
                    string output = Path.Combine(pending, "result.bin");
                    long length = new FileInfo(output).Length;
                    if (last) CheckPly(output, plan.Job.Limits!.MaxOutputMiB, ct);
                    else
                    {
                        long bound = _network.Spatial!.TransferBytes(range.End - 1, plan.Job.Limits!.MaxOutputMiB);
                        using var stream = File.OpenRead(output);
                        ActivationStream.ValidateHeader(stream, range.End, Math.Min(bound, plan.Job.Limits.MaxActivationMiB * MiB));
                    }
                    OfflineStageReference.Save(pending, request, reply);
                    if (!last) File.Delete(output);
                    receipt = new(i, digest, Digest(Path.Combine(pending, result)), Digest(Path.Combine(folder.FullName, "config.json")),
                        Digest(Path.Combine(folder.FullName, "model.safetensors")), length, reply.Seconds);
                    Match(Path.Combine(pending, "receipt.json"), JsonSerializer.SerializeToUtf8Bytes(receipt, JsonSerializerOptions.Web), false);
                    Directory.Move(folder.FullName, model);
                    Directory.Move(pending, stageRoot);
                    ++executed;
                    Console.WriteLine($"Completed stage {i}, {reply.Seconds:F3}s compute, {length} B {reply.Format}, " +
                        $"{downloaded} B verified source traffic.");
                }
                if (!last) transfers = checked(transfers + receipt.Bytes);
                input = Path.Combine(stageRoot, result);
                digest = receipt.Output;
                seconds += receipt.Seconds;
            }
            if (remaining.Count != 0) throw new InvalidDataException("Missing geometry tensors.");
            if (run.References != null)
            {
                Console.WriteLine($"Prepared {plan.Stages.Length} isolated stages and {transfers} B reference activations. " +
                    "Verify with SandboxTests --pipeline-replay.");
                return;
            }
            Console.WriteLine($"PASS {reused} resumed, {executed} computed, {transfers} B activations, " +
                $"{seconds:F3}s cumulative compute, {watch.Elapsed.TotalSeconds:F3}s this invocation, PLY {digest}.");
        }

        private Receipt VerifyStage(string folder, string model, string inputName, string outputName,
            PipelineRequest request, int index, string input, CancellationToken ct)
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(Path.Combine(folder, "receipt.json")),
                JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing spatial stage receipt.");
            Match(Path.Combine(folder, "request.json"), JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web), true);
            string output = Path.Combine(folder, outputName);
            if (receipt.Index != index || receipt.Input != input || Digest(Path.Combine(folder, inputName)) != input ||
                receipt.Bytes != new FileInfo(output).Length || receipt.Output != Digest(output) ||
                receipt.Configuration != Digest(Path.Combine(model, "config.json")) ||
                receipt.Weights != Digest(Path.Combine(model, "model.safetensors")))
                throw new InvalidDataException($"Stage {index} no longer matches its checkpoint.");
            if (outputName == "result.bin")
            {
                Match(Path.Combine(folder, "expected.ply.sha256"), Convert.FromHexString(receipt.Output), true);
                CheckPly(output, request.Parameters.Pipeline.Limits!.MaxOutputMiB, ct);
            }
            return receipt;
        }

        private static void Match(string file, byte[] bytes, bool existing)
        {
            if (existing)
            {
                if (new FileInfo(file).Length != bytes.Length || !File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException($"Incompatible resume file {Path.GetFileName(file)}.");
                return;
            }
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(true);
        }

        private static string Digest(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }
}
