using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    // Test the complete worker payload and the compiled stage boundary independently.
    // The local fixtures come from ONNX ReferenceEvaluator and a separate NumPy calculation.
    private static async Task VerifyFloat4(string directory, bool gpu)
    {
        const int reservation = 16 << 20;
        var settings = Settings();
        settings.TransferSeconds = 120;
        settings.SessionIdleSeconds = 120;
        using var first = new InferenceWorkerPool(settings);
        using var second = new InferenceWorkerPool(settings);
        var task = Guid.NewGuid();
        foreach (int opset in new[] { 23, 26 })
        foreach (int axis in new[] { 0, 1 })
        {
            string key = $"opset-{opset}-axis-{axis}";
            string root = Path.Combine(directory, key);
            byte[] Read(string file)
            {
                var path = Path.Combine(root, file);
                if (new FileInfo(path).Length is <= 0 or > 1 << 20) throw new InvalidDataException("Unexpected fixture size.");
                return File.ReadAllBytes(path);
            }

            var model = Read("model.onnx");
            var digest = SHA256.HashData(model);
            var parsed = ModelProto.Parser.ParseFrom(model);
            Check(parsed.OpsetImport.Single().Version == opset && parsed.Graph.Initializer.Single(t => t.Name == "W").DataType == 23,
                "The example must include original packed FP4 weights.");
            var profile = GraphRequirements.Inspect(parsed);
            Check(profile != null && profile.CpuOnly == (opset == 26), "Wrong runtime for a packed projection.");
            var x = TensorProto.Parser.ParseFrom(Read("input.pb"));
            var expected = TensorProto.Parser.ParseFrom(Read("expected.pb"));
            float[] values = ReadProjection(x), scores = ReadProjection(expected);
            int[] dimensions = expected.Dims.Select(n => checked((int)n)).ToArray();
            var feed = Feed(x.Name, values, x.Dims.Select(n => checked((int)n)).ToArray());
            void CompareProjection(OnnxInferenceResult output, string target)
            {
                var tensor = output.Outputs.Single();
                Check(output.Device == target && tensor.Name == expected.Name &&
                    tensor.Dimensions!.SequenceEqual(dimensions) && tensor.Data is float[] data &&
                    data.AsSpan().SequenceEqual(scores), $"Wrong FP4 result or device for {key} on {target}.");
            }

            var direct = await first.ExecuteAsync(model, [feed], task, null, WorkerDevice.Cpu, reservation, default);
            CompareProjection(direct, "cpu");
            RequireModules(first.ActiveId!.Value, decoded: false);
            var stages = Graphs.Compiler.Compile(model, [feed], reservation, 2);
            Check(stages.Count == 2 && stages[^1].IsTerminal, "The projection was not partitioned.");
            var outputs = await first.ExecuteAsync(stages[0].ModelBytes,
                stages[0].InputNames.Select(n => n == x.Name ? feed : throw new InvalidDataException()).ToArray(),
                task, null, WorkerDevice.Cpu, stages[0].EstimatedMemoryBytes, default);
            var available = new Dictionary<string, NamedOnnxValue>(StringComparer.Ordinal) { [x.Name] = feed };
            var activations = new List<string>();
            foreach (var output in outputs.Outputs)
            {
                var payload = TensorCodec.Encode(output.Data!, output.Dimensions!, reservation);
                activations.Add($"{output.Name}={Buffer.ByteLength((Array)output.Data!)}");
                available.Add(output.Name, TensorCodec.DecodeOwned(output.Name, payload));
            }
            Check(stages[1].InputNames.Any(n => n != x.Name && available.ContainsKey(n)), "No dependency crossed the cut.");
            Check(stages[1].TransferBytes <= x.RawData.Length, "An unnecessary weight or lookup table crossed the cut.");
            var result = await second.ExecuteAsync(stages[1].ModelBytes,
                stages[1].InputNames.Select(n => available[n]).ToArray(), task, null, WorkerDevice.Cpu,
                stages[1].EstimatedMemoryBytes, default);
            CompareProjection(result, "cpu");
            RequireModules(second.ActiveId!.Value, decoded: false);
            bool accelerated = gpu && opset == 23;
            if (accelerated)
            {
                using var runtime = new OnnxRuntimeService(settings);
                var actual = await runtime.ExecuteOnnxModelAsync(model, [feed], taskId: task, allowGpu: true,
                    requireAccelerator: true, memoryBudgetBytes: reservation);
                CompareProjection(actual, "gpu");
            }
            Check(SHA256.HashData(model).AsSpan().SequenceEqual(digest), "A signed source was changed.");
            Console.WriteLine($"PASS FP4 {key}, {scores.Length} exact values per run, CPU direct and two stages, " +
                $"GPU={accelerated}, cutBytes={stages[1].TransferBytes}, activations={string.Join(",", activations)}.");
        }
    }

    private static float[] ReadProjection(TensorProto tensor)
    {
        if (tensor.DataType != 1 || tensor.Dims.Count != 2 || tensor.Dims.Any(n => n is <= 0 or > 256) ||
            tensor.RawData.Length != tensor.Dims[0] * tensor.Dims[1] * sizeof(float))
            throw new InvalidDataException("Expected a small dense FP32 matrix.");
        var values = MemoryMarshal.Cast<byte, float>(tensor.RawData.Span).ToArray();
        if (!values.All(float.IsFinite)) throw new InvalidDataException("Non-finite reference.");
        return values;
    }
}
