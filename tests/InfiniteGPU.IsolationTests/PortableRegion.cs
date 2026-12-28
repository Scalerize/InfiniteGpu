using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyPortableRegion(OnnxRuntimeService worker, OrtRegionBackend backend)
    {
        int[] shape = [1, 16, 8, 8];
        var input = new TensorSpec(ScalarType.Float32, Array.ConvertAll(shape, axis => (long)axis));
        var region = new Region([input, input],
            [new(new TensorOperation(OperationKind.Add), [0, 1]), new(new TensorOperation(OperationKind.Relu), [2])],
            [3], 4L * input.Bytes);
        // OrtRegionBackend.Compile uses this same exporter. Reuse its exact wire representation
        // for the cold and warm runs in an independent process.
        byte[] model = RegionModel.Compile(region, default);
        byte[] digest = SHA256.HashData(model);
        var engine = new RegionRuntime([backend]);
        var processor = backend.Target.Processor;
        var policy = new ExecutionPolicy(processor, AcceleratorsAllowed: processor != Processor.Cpu);
        string device = processor.ToString().ToLowerInvariant();
        var task = Guid.NewGuid();
        var before = worker.InferenceStatistics;

        for (int pass = 0; pass < 2; pass++)
        {
            // Exact binary fractions exercise both sides of ReLU and expose stale inputs on reuse.
            int count = input.Bytes / sizeof(float);
            float[] x = new float[count], y = new float[count], expected = new float[count];
            for (int i = 0; i < count; i++)
            {
                x[i] = (i % 17 - 8) * 0.25f;
                y[i] = (i % 7 - 3 + pass) * 0.5f;
                expected[i] = MathF.Max(0, x[i] + y[i]);
            }
            var direct = engine.Execute(region,
                [MemoryMarshal.AsBytes(x.AsSpan()).ToArray(), MemoryMarshal.AsBytes(y.AsSpan()).ToArray()],
                policy, default);
            Check(direct.Target == backend.Target && direct.Unavailable.IsEmpty &&
                MemoryMarshal.Cast<byte, float>(direct.Tensors.Single()).SequenceEqual(expected),
                $"Incorrect direct FP32 region on {device}.");

            var isolated = await worker.ExecuteOnnxModelAsync(model,
                [Feed(RegionModel.Name(0), x, shape), Feed(RegionModel.Name(1), y, shape)],
                taskId: task, allowGpu: processor == Processor.Gpu, verifiedHash: digest,
                allowNpu: processor == Processor.Npu, requireAccelerator: processor != Processor.Cpu,
                memoryBudgetBytes: 4L << 20);
            var output = isolated.Outputs.Single();
            Check(isolated.Device == device && output.Name == RegionModel.Name(region.Outputs.Single()) &&
                output.Dimensions is { } dimensions && dimensions.SequenceEqual(shape) &&
                output.Data is float[] values && values.SequenceEqual(expected),
                $"Incorrect AppContainer FP32 region on {device}.");
        }
        var after = worker.InferenceStatistics;
        Check(after.Starts == before.Starts + 1 && after.Reuses == before.Reuses + 1,
            "The isolated region did not reuse its reserved worker.");
        Console.WriteLine($"PASS FP32 Add + Relu on {backend.Target.Provider}: direct and AppContainer, " +
            $"cold and warm, {input.Bytes / sizeof(float)} outputs per run, SHA-256 {Convert.ToHexStringLower(digest)}.");
    }
}
