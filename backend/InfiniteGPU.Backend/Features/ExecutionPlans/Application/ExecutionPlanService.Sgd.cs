using System.Text.Json;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Shared.Services;

public sealed partial class ExecutionPlanService
{
    // Called under the same parent lock as completion and payment. The last
    // batch can reach its join ahead of an earlier one, or the reverse. Only
    // their intersection may create the single optimizer subtask.
    private async Task<int> TryScheduleCommitAsync(PlanContext plan, PlanVertex[] stages,
        CreateTaskCommand.InferenceParameters original, CancellationToken ct)
    {
        var terminal = stages[^1];
        var prior = await _store.PriorAsync(plan, terminal.Id, ct);
        if (prior == null) return 0;
        var last = plan with { Batch = plan.Batches - 1 };
        var affected = terminal.Parents.Select(i => stages[i].Id).Append(terminal.Id).ToArray();
        var attempts = await _store.GetAttemptsAsync(last, affected, ct);
        if (attempts.ContainsKey(terminal.Id)) return 0;
        var inputs = new Dictionary<Guid, BatchArtifact[]>();
        foreach (var index in terminal.Parents)
        {
            var parent = stages[index];
            if (!attempts.TryGetValue(parent.Id, out var item) || item.Status != SubtaskStatus.Completed)
                return 0;
            inputs.Add(parent.Id, ReadArtifacts(last, parent, item));
        }

        var references = new SgdContributionDto[last.Batch];
        if (references.Length != prior.Length) throw new InvalidOperationException("Incomplete microbatch barrier.");
        for (int i = 0; i < references.Length; i++)
        {
            var row = prior[i];
            if (row.Rank != i) throw new InvalidOperationException("Missing or repeated microbatch.");
            references[i] = ReadContribution(plan.TaskId, row.Subtask, row.Result);
        }
        _store.Add(Build(last, stages, terminal, last.Batch, original, inputs, references));
        return 1;
    }

    private static SgdContributionDto ReadContribution(Guid task, Guid producer, string? result)
    {
        var outputs = JsonSerializer.Deserialize<StageResult>(result ?? "{}", PlanGraph.Json)?.Outputs;
        if (outputs is not [{ TensorName: SgdMicroBatchDto.Output, Format: "igt",
                PayloadType: InferencePayloadType.Binary } output] ||
            !PlanGraph.IsDigest(output.Sha256) ||
            !ArtifactReference.IsFor(output.FileUrl, task, producer, TaskUploadFileType.Output, output.TensorName, "igt"))
            throw new InvalidOperationException("Missing or invalid gradient contribution.");
        return new(producer, output.FileUrl, output.Sha256);
    }

    private static SgdMicroBatchDto BatchContract(PlanContext plan, CapturedProgramPlan owner, PlanVertex terminal,
        int batch, SgdContributionDto[]? prior)
    {
        if ((prior?.Length ?? 0) != (batch == plan.Batches - 1 ? batch : 0))
            throw new InvalidOperationException("Only a complete training barrier may run the optimizer.");
        string version = SgdMicroBatchDto.Fingerprint(plan.PlanId, owner.TrainingRound,
            owner.CapturedSgd.ProgramSha256, terminal.Digest, plan.Batches);
        return new(plan.PlanId, owner.TrainingRound.ExpectedSamples!.Value, version, owner.ContributionBytes, prior ?? []);
    }
}
