using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Drive real capture, partitioning and execution against independent offline references.</summary>
internal static class ReferencePlans
{
    internal const int Limit = 16 << 20;
    private static readonly (int Rows, int Steps)[] Cases = [(3, 11), (1, 3), (4, 7)];

    internal static async Task<int> CaptureAsync(string root, OfflineCheckpoint transport, HubClient hub,
        GraphImport request, string[] outputs, CancellationToken ct)
    {
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-Reference-");
        try
        {
            string path = Path.Combine(work.FullName, "capture.onnx");
            var graph = (await BackgroundWorkService.CaptureGraphAsync(hub, request, path, Limit, Limit,
                Guid.NewGuid().ToString("N"), ct)).Graph;
            var header = await File.ReadAllBytesAsync(path, ct);
            using var stream = new MemoryStream(header, writable: false);
            var package = await PinnedOnnxPackage.InspectAsync(hub, graph, stream, Limit, Limit, ct);
            if (package is not { Captured: true, WeightBytes: > 0 } ||
                package.Repository != request.Repository || package.Revision != request.Revision || transport.PayloadBytes != 0)
                throw new InvalidDataException("A capture must use only the pinned metadata.");
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, ct);
            var signature = new OnnxParsingService().GetInputOutputNames(path, ct);
            var spec = new OnnxCompilationDto(Limit, 32, package, 64 << 20) { MaxStageRuns = 32 };
            string[] inputNames = signature.Inputs.Select(p => p.Name).ToArray();
            int comparisons = await CheckPlansAsync(root, index.Graph, inputNames, outputs, hub, ct, spec, index.Files);
            if (transport.PayloadBytes <= 0) throw new InvalidDataException("No checkpoint data was read.");
            return comparisons;
        }
        finally { work.Delete(true); }
    }

    internal static async Task<int> CheckPlansAsync(string root, byte[] graph, string[] order, string[] outputs,
        HubClient hub,
        CancellationToken ct, OnnxCompilationDto? spec = null, IReadOnlyDictionary<string, long>? files = null)
    {
        bool capture = spec != null;
        string source = capture ? "hf" : "onnx";
        var devices = Enumerable.Repeat(new StageCapacityDto(128L << 20, 1L << 30), 3).ToArray();
        int comparisons = 0;
        for (int i = 0; i < Cases.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var (rows, steps) = Cases[i];
            NamedOnnxValue FromDisk(string name)
            {
                if (name is not ("input_ids" or "token_type_ids" or "attention_mask" or
                    "last_hidden_state" or "pooler_output" or "logits")) throw new InvalidDataException("Unexpected tensor name.");
                return NumpyTensor.Decode(name, OfflineCheckpoint.Read(Path.Combine(root, $"{i}-{name}.npy"), 1 << 20));
            }
            var inputs = order.Select(FromDisk).ToArray();
            int[] shape = [rows, steps];
            // Some library exports use the default all-zero segment IDs supplied in this fixture.
            if (!order.Contains("input_ids") || !order.Contains("attention_mask") ||
                inputs.Any(v => !v.AsTensor<long>().Dimensions.SequenceEqual(shape)))
                throw new InvalidDataException("The two formats need identical inputs.");
            if (!capture) comparisons += Verify("onnx", 1, shape, [Execute(graph, inputs)], FromDisk, outputs);
            foreach (string split in new[] { "layers", "tensor", "inputs" })
            {
                if (split == "inputs" && rows == 1) continue;
                int batches = split == "inputs" ? 2 : 1;
                int requested = split == "inputs" ? 1 : split == "tensor" ? 2 : 3;
                var stages = Graphs.Compiler.CompileSource(graph, inputs, 0, null,
                    requested, ct, batches, devices, spec, files,
                    tensorParallel: split == "tensor", canReplicateInputs: true).ToArray();
                if (stages.Length < requested || !stages[^1].IsTerminal ||
                    stages.Any(s => s.MicroBatchCount != batches) ||
                    split == "tensor" && !stages.Any(s => s.PredecessorIndices.Count > 1))
                    throw new InvalidDataException($"Partition {source}/{split} was not materialized.");
                var parts = new List<Dictionary<string, NamedOnnxValue>>();
                for (int b = 0; b < batches; ++b)
                {
                    var values = (batches == 1 ? inputs : InferenceTensors.Slice(inputs, b, batches, stages[0].SliceInputNames))
                        .ToDictionary(x => x.Name, StringComparer.Ordinal);
                    var results = new Dictionary<int, Dictionary<string, NamedOnnxValue>>();
                    foreach (var stage in stages)
                    {
                        var feeds = stage.InputNames.Select(name => values.TryGetValue(name, out var input) ? input :
                            stage.PredecessorIndices.Select(p => results[p]).Single(r => r.ContainsKey(name))[name]).ToArray();
                        var model = spec == null ? stage.ModelBytes : await PinnedOnnxPackage.ExpandAsync(hub, spec with
                            { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, ct);
                        var admission = new ExecutionAdmission(model, stage.EstimatedMemoryBytes, Limit, ct, ExecutionAdmission.InstalledKernels);
                        admission.Verify(feeds, ct);
                        results.Add(stage.Index, Execute(admission.Executable, feeds));
                    }
                    parts.Add(results[stages[^1].Index]);
                }
                comparisons += Verify(source + "_" + split, stages.Length, shape, parts, FromDisk, outputs);
            }
        }
        return comparisons;
    }

    private static int Verify(string route, int stages, int[] shape,
        IReadOnlyList<Dictionary<string, NamedOnnxValue>> results,
        Func<string, NamedOnnxValue> fromDisk, string[] names)
    {
        if (results.Any(r => r.Count != names.Length || !names.All(r.ContainsKey)))
            throw new InvalidDataException("Missing or unexpected library outputs.");
        foreach (var name in names)
        {
            var expected = fromDisk(name).AsTensor<float>();
            float max = 0;
            double maxRelative = 0, maxRatio = 0;
            int offset = 0;
            foreach (var result in results)
            {
                var actual = result[name].AsTensor<float>();
                if (!expected.Dimensions[1..].SequenceEqual(actual.Dimensions[1..]) ||
                    actual.Dimensions[0] <= 0 || actual.Length > expected.Length - offset)
                    throw new InvalidDataException("Unexpected output dimensions.");
                for (int j = 0; j < actual.Length; ++j)
                {
                    float reference = expected.GetValue(offset++);
                    float error = Math.Abs(actual.GetValue(j) - reference);
                    float tolerance = 2e-5f + 1e-5f * Math.Abs(reference);
                    if (!float.IsFinite(error) || error > tolerance)
                        throw new InvalidDataException($"Reference mismatch for {route}/{name} element {offset - 1}, error={error:G7}.");
                    max = Math.Max(max, error);
                    maxRatio = Math.Max(maxRatio, (double)error / tolerance);
                    if (reference != 0) maxRelative = Math.Max(maxRelative, (double)error / Math.Abs(reference));
                }
            }
            if (offset != expected.Length) throw new InvalidDataException("Missing rows.");
            Console.WriteLine(FormattableString.Invariant(
                $"Verified {route}, stages={stages}, batches={results.Count}, batch={shape[0]}, tokens={shape[1]}, {name}={expected.Length}, maxAbs={max:G7}, maxRelativeNonZero={maxRelative:G7}, maxToleranceRatio={maxRatio:G7}."));
        }
        return names.Length;
    }

    private static Dictionary<string, NamedOnnxValue> Execute(byte[] model, NamedOnnxValue[] feeds)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(model, options);
        using var output = session.Run(feeds);
        return output.ToDictionary(result => result.Name, result =>
        {
            var value = InferenceTensors.Copy(result, Limit);
            return NumpyTensor.Decode(result.Name, NumpyTensor.Encode(value.Data!, value.Dimensions!, Limit));
        });
    }
}
