using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Compare activation bytes and checkpoint accesses on the identical recorded
/// range. Counts logical tensor bytes, including fused spans, independently of the OS cache.</summary>
internal static class SpatialReadChecks
{
    internal static void Verify(string recording, int index, string mode, CancellationToken ct, int? tile = null)
    {
        var (work, model, request, limits, plan, spatial) = SpatialCapture.Open(recording, index);
        if (plan.First >= spatial.Image.Blocks || plan.Count < 2 || plan.First + plan.Count >= spatial.DecoderStart ||
            plan.StreamFromBytes != 0 || mode is not ("resident" or "sequential"))
            throw new ArgumentException("Expected a recorded, unstreamed image stage and resident or sequential mode.");
        if (tile != null)
        {
            if (tile < 1 || plan.First + plan.Count > spatial.Image.NumHiddenLayers)
                throw new ArgumentException("A grouping probe needs image-only blocks and a positive tile.");
            limits = limits with { PrefillChunkTokens = tile.Value };
        }
        var archive = new SafeTensorArchive(model);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-ImageReads-");
        long baseline = Tensor.TotalCount;
        try
        {
            string input = plan.First == 0 ? "input.image" : "input.activation";
            File.Copy(Path.Combine(work, input), Path.Combine(root.FullName, input));
            var args = request.Parameters;
            // A one-stage context keeps all weights. Preserve the same block indices
            // for the direct encoder comparison, even on a middle range.
            if (mode == "resident") args = args with { Partition = new([plan], 0) };
            set_num_threads(request.Threads);
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var reads = new List<WeightSlice>();
            long start = Stopwatch.GetTimestamp();
            using (var scope = NewDisposeScope())
            using (var inference = inference_mode())
            using (var matrix = plan.MatrixWorkspaceBytes == 0 ? null :
                new AdaptiveMatrix(plan.MatrixWorkspaceBytes, limits.MatrixRelativeTolerance))
            using (var weights = new ModelWeights(archive, ct, matrix: matrix) { ObserveRead = reads.Add })
            {
                var context = new StageContext(root.FullName, model, weights, args, limits, ct);
                var reply = new SpatialGenerationModel(context, spatial).Run();
                if (reply.Format != "igpa") throw new InvalidDataException("Expected a transferred activation.");
            }
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            process.Refresh();
            double consumed = (process.TotalProcessorTime - cpu).TotalSeconds;
            long peak = process.PeakPagedMemorySize64;
            using var expected = File.OpenRead(Path.Combine(work, "expected.activation"));
            using var actual = File.OpenRead(Path.Combine(root.FullName, "result.bin"));
            bool identical = SHA256.HashData(actual).AsSpan().SequenceEqual(SHA256.HashData(expected));
            if (!identical)
            {
                if (tile == null) throw new InvalidDataException("Changing the stage weight lifetime changed the activation.");
                CompareMaps(expected.Name, actual.Name);
            }
            var intervals = reads.OrderBy(r => r.File, StringComparer.Ordinal).ThenBy(r => r.Offset).ToArray();
            for (int i = 1; i < intervals.Length; ++i)
                if (intervals[i - 1].File == intervals[i].File &&
                    intervals[i - 1].Offset + intervals[i - 1].Length > intervals[i].Offset)
                    throw new InvalidDataException("A weight was read a second time.");
            long total = reads.Sum(r => r.Length);
            if (total != archive.Tensors.Sum(r => r.Length))
                throw new InvalidDataException($"Read {total} bytes, inconsistent with the assigned tensors.");
            int layers = Math.Min(plan.First + plan.Count, spatial.Image.Blocks) - Math.Max(plan.First, 1);
            Console.WriteLine($"PASS {mode}, stage {index}, {request.Threads} threads, tile {limits.PrefillChunkTokens}, " +
                $"{actual.Length} IGPA bytes, identical={identical}, " +
                $"{reads.Count} reads, {total} logical bytes, zero repeats, {elapsed:F3}s, CPU {consumed:F3}s, " +
                $"{layers / elapsed:F3} image layers/s, peak commit {peak / 1048576d:F1} MiB.");

            void CompareMaps(string referencePath, string actualPath)
            {
                using var scope = NewDisposeScope();
                using var weights = new ModelWeights(archive, ct);
                var image = spatial.Image;
                var parameters = request.Parameters;
                var partition = parameters.Partition! with { Index = index + 1 };
                int maps = 2 + image.LayerIndices.Count(i => i + 1 < plan.First + plan.Count - 1);
                var ceilings = Enumerable.Repeat(ActivationLimit.Floats(3, image.Tokens, image.HiddenSize), maps).ToArray();
                Tensor[] Read(string path, string name)
                {
                    var folder = root.CreateSubdirectory(name).FullName;
                    var context = new StageContext(folder, model, weights, parameters with { Partition = partition }, limits, ct);
                    File.Copy(path, context.InputPath);
                    using var frame = new ActivationStream(context, false);
                    var result = frame.ReadBounded(ceilings);
                    frame.ExpectEnd();
                    return result;
                }
                var left = Read(referencePath, "reference");
                var right = Read(actualPath, "computed");
                var error = new ActivationError();
                for (int i = 0; i < maps; ++i)
                {
                    if (!left[i].shape.AsSpan().SequenceEqual([1L, image.Tokens, image.HiddenSize]))
                        throw new InvalidDataException("Incorrect spatial activation shape.");
                    error.Add(left[i], right[i]);
                }
                error.Verify(1e-4f);
            }
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("The section retained tensors.");
    }
}
