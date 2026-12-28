using InfiniteGPU.Contracts.Models;
using JobStatus = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Runtime.Delegation;

/// <summary>Bind the single settled line to the original invocation after a scheduler replacement.</summary>
internal static class RegionAttemptProof
{
    private sealed record History(Guid TaskId, JobStatus? Status, bool? Synthetic, Node[]? Nodes);
    private sealed record Node(Guid SubtaskId, SubtaskStatus? Status, string? Phase, Guid? ReplacedBy,
        int Attempt, string? ChargedUsd, int? ItemIndex, int? ItemCount, int? Stage, string? RegionPhase);

    internal static async Task VerifyAsync(RegionApi api, Guid task, Guid initial, Guid settled, decimal charged,
        string? logicalPhase, CancellationToken ct)
    {
        var history = await api.RecoverAsync<History>($"/api/tasks/{task:D}/topology", null, ct).ConfigureAwait(false);
        if (history.TaskId != task || history.Status != JobStatus.Completed || history.Synthetic != false ||
            history.Nodes is not { Length: >= 2 and <= 32 } nodes)
            throw Invalid();

        // Only the scheduler can link attempts. Neither an artifact URL nor a new
        // receipt id is evidence that the first reservation was replaced.
        var visited = new HashSet<Guid>();
        Guid expected = initial;
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (node is not { Phase: "inference", ItemIndex: 0, ItemCount: 1, Stage: null } ||
                node.RegionPhase != logicalPhase || node.Attempt != i + 1 || node.SubtaskId != expected || !visited.Add(expected))
                throw Invalid();
            if (i == nodes.Length - 1)
            {
                if (expected != settled || node.Status != SubtaskStatus.Completed || node.ReplacedBy != null ||
                    RegionBudget.Usd(node.ChargedUsd) != charged) throw Invalid();
            }
            else
            {
                if (node.Status != SubtaskStatus.Failed || node.ReplacedBy is not Guid next || next == Guid.Empty ||
                    RegionBudget.Usd(node.ChargedUsd) != 0) throw Invalid();
                expected = next;
            }
        }
    }

    private static InvalidDataException Invalid() => new("Unverified region replacement history.");
}
