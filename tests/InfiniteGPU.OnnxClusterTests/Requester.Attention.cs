using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Onnx;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Prove the executed hashes are the stages of a head-parallel graph, without
    // granting the request client access to any provider's private storage URL.
    private static async Task VerifyHeadBandsAsync(ModelCase fixture, PlanTrace plan, Lease[] assignments, SubtaskDto[] jobs,
        CancellationToken ct)
    {
        const int ranks = 2;
        var devices = Enumerable.Repeat(new StageCapacityDto(64 << 20, 1L << 30), ranks).ToArray();
        var stages = await VerifyProgramsAsync(fixture, plan, ranks, devices, jobs, ct);
        var actual = plan.Stages.OrderBy(s => s.Index).ToArray();
        var bands = stages.Where(s =>
        {
            var nodes = ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node;
            return nodes.Count(n => n.OpType == "Softmax") == 1 && nodes.Count(n => n.OpType == "MatMul") >= 5;
        }).ToArray();
        Check(bands.Length == ranks && stages.Any(s => bands.All(b => s.PredecessorIndices.Contains(b.Index))) &&
            bands.All(b => !b.PredecessorIndices.Any(i => bands.Any(other => other.Index == i))),
            "Two independent branches with local Q/K/V projections must feed one reduction.");
        var workers = assignments.Where(a => bands.Any(b => actual[b.Index].Id == a.ExecutionStageId)).ToArray();
        Check(workers.Length == ranks * fixture.Batches, "A rank or batch did not acquire exactly one lease.");
        Console.WriteLine($"Verified head bands, ranks={ranks}, leases={workers.Length}, " +
            $"devices={workers.Select(w => w.DeviceId).Distinct().Count()}, hashes={actual.Length}, " +
            $"peak={stages.Max(s => s.EstimatedMemoryBytes)}, exchange={stages.Sum(s => s.TransferBytes)}.");
    }

    private static async Task<CompiledOnnxStage[]> VerifyProgramsAsync(ModelCase fixture, PlanTrace plan, int ranks,
        StageCapacityDto[]? devices, SubtaskDto[] jobs, CancellationToken ct, Split split = Split.Tensor)
    {
        using var stream = new MemoryStream(fixture.Model, writable: false);
        // A direct upload can retain its original bytes. Only the bounded
        // compiler converts raw_data into references to the local download.
        var compilation = jobs.Single(j => j.ExecutionSpec?.RunMode == "compile").ExecutionSpec!.Compilation;
        var source = compilation == null ? null : await new OnnxSignatureReader(stream, ct).IndexForCompilationAsync();
        var inputs = fixture.Files.Select(file => NumpyTensor.Decode(file.Key, file.Value)).ToArray();
        var stages = Graphs.Compiler.CompileSource(source?.Metadata ?? fixture.Model, inputs, 0, source?.Streams, ranks,
            ct, fixture.Batches, devices, compilation, tensorParallel: split is Split.Tensor or Split.InputTensor,
            canReplicateInputs: true, allowIterationReuse: split is Split.Intervals2 or Split.Intervals3).ToArray();
        var actual = plan.Stages.OrderBy(s => s.Index).ToArray();
        Check(actual.Length == stages.Length, "The submitted plan has a different number of stages.");
        static string[] Names(string json) => JsonSerializer.Deserialize<string[]>(json)!;
        foreach (var stage in stages)
        {
            var persisted = actual[stage.Index];
            bool digest = persisted.ModelSha256.Equals(Convert.ToHexString(SHA256.HashData(stage.ModelBytes)),
                StringComparison.OrdinalIgnoreCase);
            bool ports = Names(persisted.InputNamesJson).SequenceEqual(stage.InputNames) &&
                Names(persisted.OutputNamesJson).SequenceEqual(stage.OutputNames);
            bool dependencies = JsonSerializer.Deserialize<int[]>(persisted.PredecessorIndicesJson)!
                .SequenceEqual(stage.PredecessorIndices);
            Check(digest && ports && dependencies && persisted.ModelSizeBytes == stage.ModelBytes.LongLength &&
                    persisted.EstimatedPeakMemoryBytes == stage.EstimatedMemoryBytes,
                $"Stage {stage.Index}, digest={digest}, ports={ports}, dependencies={dependencies}, " +
                $"bytes={persisted.ModelSizeBytes}/{stage.ModelBytes.LongLength}, " +
                $"peak={persisted.EstimatedPeakMemoryBytes}/{stage.EstimatedMemoryBytes}.");
        }
        return stages;
    }
}
