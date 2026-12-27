using System.Text.Json;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

internal sealed partial class TaskEvidence
{
    // Stage numbers restart at every compile. The compiler's subtask ID is
    // also the plan ID stored as BatchGroupId on all its execution attempts.
    private static Dictionary<Guid, Guid[]> PlaceCaptured(Node[] rows, Dictionary<Guid, Position> positions)
    {
        var links = new Dictionary<Guid, Guid[]>();
        var compilers = rows.Where(r => positions[r.Id] is { Phase: "compile", Round: not null })
            .OrderBy(r => positions[r.Id].Round).ToArray();
        if (compilers.Length == 0) return links;

        var stages = rows.Where(r => r.Stage.HasValue && r.Group.HasValue).ToLookup(r => r.Group!.Value);
        var commits = new Dictionary<int, (Guid Id, int Level)>();
        foreach (var compiler in compilers)
        {
            var info = positions[compiler.Id];
            int round = info.Round!.Value;
            bool resumed = commits.TryGetValue(round - 1, out var previous);
            int start = resumed ? previous.Level + 1 : 0;
            positions[compiler.Id] = info with { Level = start };
            links[compiler.Id] = resumed ? [previous.Id] : [];

            var plan = stages[compiler.Id];
            var active = plan.Where(r => r.Next == null).ToLookup(r => (r.Stage, r.Shard));
            foreach (var row in plan)
            {
                var place = positions[row.Id];
                var inputs = JsonSerializer.Deserialize<int[]>(row.Parents ?? "[]") ?? [];
                IEnumerable<Guid> parents = inputs.Length == 0 ? [compiler.Id] :
                    inputs.SelectMany(index => active[(index, row.Shard)]).Select(node => node.Id);
                int depth = start + 1 + row.Level.GetValueOrDefault();
                if (place.Phase == "training-step")
                {
                    if (row.Shards > 1)
                    {
                        // Only the last micro-batch consumes the contributions
                        // produced by the other instances of this terminal.
                        depth++;
                        parents = parents.Concat(plan.Where(item => item.Next == null &&
                            item.Stage == row.Stage && item.Shard < row.Shard).Select(item => item.Id));
                    }
                    if (row.Next == null) commits[round] = (row.Id, depth);
                }
                positions[row.Id] = place with { Level = depth, Round = round };
                links[row.Id] = parents.ToArray();
            }
        }
        return links;
    }
}
