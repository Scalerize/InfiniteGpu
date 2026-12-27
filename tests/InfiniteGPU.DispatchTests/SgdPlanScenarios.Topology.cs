using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task VerifySgdTopologyAsync(AppDbContext db, Guid id, int width, int batches)
    {
        var trace = Present(await new TaskEvidence(db, new RunContext()).TopologyAsync(Requester, id, _ct));
        var all = trace.Nodes.ToDictionary(node => node.SubtaskId);
        Require(all.Count == 2 * (1 + width * batches) && all.Values.All(n => n.Round is 0 or 1 &&
            n.Predecessors.All(p => all[p].Level < n.Level)));
        Guid? previous = null;
        for (int step = 0; step < 2; step++)
        {
            var current = all.Values.Where(node => node.Round == step).ToArray();
            var compiler = current.Single(n => n.Phase == "compile");
            Require(compiler.Predecessors.SequenceEqual(previous is Guid commit ? [commit] : Array.Empty<Guid>()));
            var owner = current.Single(n => n.Phase == "training-step");
            Require(owner.ItemIndex == batches - 1 && owner.Stage == width - 1);
            var prior = current.Where(n => n.Stage == owner.Stage && n.SubtaskId != owner.SubtaskId).ToArray();
            Require(prior.Length == batches - 1);
            foreach (var item in current.Where(n => n.Stage.HasValue))
            {
                IEnumerable<Guid> expected = item.Stage == width - 1 && width > 1
                    ? current.Where(n => n.ItemIndex == item.ItemIndex && n.Stage < width - 1).Select(n => n.SubtaskId)
                    : [compiler.SubtaskId];
                if (item.SubtaskId == owner.SubtaskId) expected = expected.Concat(prior.Select(n => n.SubtaskId));
                Require(item.Predecessors.Order().SequenceEqual(expected.Order()));
            }
            previous = owner.SubtaskId;
        }
    }
}
