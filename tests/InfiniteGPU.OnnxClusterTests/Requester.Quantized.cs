using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Match persisted hashes, ports and stage sizes to the compiled programs.
    // The local reconstruction does not require the providers' download tickets.
    private static async Task VerifyQuantizedProgramsAsync(ModelCase fixture, PlanTrace plan, Split split,
        SubtaskDto[] jobs, Lease[] executions, CancellationToken ct)
    {
        int requested = split switch
        {
            Split.Inputs => 1,
            Split.InputTensor => 2,
            Split.InputLayers => 3,
            _ => throw new InvalidDataException("Unexpected quantized split.")
        };
        var devices = Enumerable.Repeat(new StageCapacityDto(64 << 20, 1L << 30), 3).ToArray();
        var stages = await VerifyProgramsAsync(fixture, plan, requested, devices, jobs, ct, split);
        var programs = stages.Select(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes)).ToArray();
        if (fixture.Name == ModelCase.ExtendedProjection)
        {
            Check(jobs.All(job => job.ExecutionSpec is { KernelProfile.CpuOnly: true, CompilerRequiresAccelerator: false } &&
                    job.ResourceRequirements is { RequiresGpu: false, RequiresNpu: false, VideoMemoryBytes: 0 }) &&
                programs.All(program => program.OpsetImport.Single(i => i.Domain.Length == 0).Version == 26 &&
                    GraphRequirements.Inspect(program)?.CpuOnly == true),
                "The CPU-only requirement was lost after compiling the opset 26 program.");
            Console.WriteLine($"Verified CPU extension, opset=26, runtime={KernelRuntimeDto.CpuVersion}, " +
                $"programs={programs.Length}, grants={jobs.Length}.");
        }
        var graphs = programs.Select(program => program.Graph).ToArray();
        var original = ModelProto.Parser.ParseFrom(fixture.Model).Graph.Initializer[0];
        var packed = graphs.SelectMany(graph => graph.Node.Where(op => op.OpType == "MatMulNBits")
            .Select(op => graph.Initializer.Single(value => value.Name == op.Input[1]))).ToArray();
        bool splitPacked = split == Split.InputTensor && fixture.Name != "quantized";
        Check(packed.Length == (splitPacked ? 2 : 1) &&
            packed.Sum(p => p.Dims[0]) == original.Dims[0] &&
            packed.All(p => p.Dims.Skip(1).SequenceEqual(original.Dims.Skip(1))) &&
            packed.SelectMany(p => p.RawData).SequenceEqual(original.RawData),
            "The four-bit table was copied, altered or unpacked before execution.");
        var ops = graphs.SelectMany(graph => graph.Node).ToArray();
        int products = ops.Count(node => node.OpType == "MatMul");
        Check(products == (split == Split.InputTensor && !splitPacked ? 2 : 1) &&
            ops.Count(node => node.OpType == "BiasGelu") == 1,
            "The input projection or bias was duplicated by the dense split.");
        var owners = executions.ToDictionary(lease => lease.SubtaskId, lease => lease.ExecutionStageId);
        foreach (var stage in stages)
        {
            var id = plan.Stages[stage.Index].Id;
            var assigned = jobs.Where(job => owners.TryGetValue(job.Id, out var owner) && owner == id).ToArray();
            bool sliced = stage.InputNames.Contains("x");
            Check(assigned.Length == fixture.Batches && assigned.All(job => job.ExecutionSpec is { } spec &&
                    spec.SliceInputs == sliced && spec.SliceInputNames.Count == (sliced ? 1 : 0) &&
                    (!sliced || spec.SliceInputNames.Single() == "x")),
                "A shared bias was sliced along the sample dimension.");
        }
        Console.WriteLine($"Verified four-bit program, packed={original.RawData.Length}, copies=1, bands={packed.Length}, " +
            $"dense={products}, hashes={stages.Length}.");
    }
}
