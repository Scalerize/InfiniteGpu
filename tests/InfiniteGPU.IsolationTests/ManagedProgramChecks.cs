using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyManagedProgramsAsync()
    {
        const int budget = 32 << 20;
        var spec = new TensorSpec(ScalarType.Float32, [2, 2]);
        using var pool = new InferenceWorkerPool(Settings());
        foreach (var phase in new[] { RegionPhase.Inference, RegionPhase.Forward, RegionPhase.Backward })
        {
            var graph = new Region([spec, spec],
                [new(new SpecialArithmetic(OperationKind.CopySign), [0, 1])], [2], budget) { Phase = phase };
            byte[] cpu = RegionModel.CompileCpu(graph, default);
            var device = WorkerDevice.Cpu with { Phase = phase };
            var result = await pool.ExecuteAsync(cpu,
                [Feed("t0", [1f, 2f, -3f, 4f], 2, 2), Feed("t1", [-1f, 1f, -1f, 1f], 2, 2)],
                Guid.NewGuid(), null, device, budget, default);
            Check(result.Device == "cpu" && result.Outputs.Single() is { Name: "t2", Data: float[] data } &&
                data.AsSpan().SequenceEqual([-1f, 2f, -3f, 4f]) &&
                result.Attempts is [{ Outcome: RegionOutcome.Executed, StepCount: 1, InputBytes: 32, OutputBytes: 16 } proof] &&
                proof.Phase == phase && proof.Observed == new ExecutionTarget(Processor.Cpu, "ManagedCpu") &&
                proof.Observed == proof.Planned, "The computation lost data, logical phase or CPU execution evidence.");
            Console.WriteLine($"PASS isolated {phase} C# CPU kernel with verified inputs, outputs and placement.");

            var imported = new Region([spec, spec],
                [new(new TensorOperation(OperationKind.Sub), [0, 1]),
                 new(new TensorOperation(OperationKind.Relu), [2])], [3], budget) { Phase = phase };
            byte[] onnx = RegionModel.Compile(imported, default);
            var task = Guid.NewGuid();
            for (int i = 0; i < 2; ++i)
            {
                var computed = await pool.ExecuteAsync(onnx,
                    [Feed("t1", [2f, -1f, 4f, 1f], 2, 2), Feed("t0", [1f, 2f + i, -3f, 4f], 2, 2)],
                    task, null, device, budget, default);
                Check(computed.Device == "cpu" && computed.Outputs.Single() is { Name: "t3", Data: float[] values } &&
                    values.AsSpan().SequenceEqual([0f, 3f + i, 0f, 3f]) &&
                    computed.Attempts is [{ Outcome: RegionOutcome.Executed, StepCount: 2, InputBytes: 32, OutputBytes: 16 } ran] &&
                    ran.Phase == phase && ran.Observed == new ExecutionTarget(Processor.Cpu, "ManagedCpu") &&
                    ran.Observed == ran.Planned, "The imported ONNX graph did not use the verified dense CPU path.");
            }
            Console.WriteLine($"PASS isolated {phase} imported ONNX, dense CPU initial and repeated execution.");
        }
    }
}
