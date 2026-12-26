using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task DecoderEvidenceAsync(AppDbContext db, TaskEvidence evidence)
    {
        var model = new HubRevision("private/decoder", new string('b', 40), false, new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 4, HiddenSize = 512, IntermediateSize = 1024,
            NumAttentionHeads = 8, NumKeyValueHeads = 4, MaxPositionEmbeddings = 512, VocabSize = 8192
        });
        var resident = new Workload(128, 16, SourceWeightBytes: 4);
        var streamed = resident with { StreamWeights = true };
        LayerRange[] consecutive = [new(0, 1), new(1, 2), new(3, 1)];
        LayerRange[] shared =
        [
            new(0, 4) { Slice = new(0, 2, 0, 8, 0, 4, 0, 384) { TokenCount = 3072 } },
            new(0, 4) { Slice = new(1, 2, 8, 0, 4, 0, 384, 640) { FirstToken = 3072, TokenCount = 5120 } }
        ];

        var single = await ReadAsync([new(0, 4)], streamed with { PhaseWeights = true, SliceWeightRows = true },
            retired: 2);
        Require(single.Nodes is [{ Level: 0, Predecessors.Count: 0, FirstLayer: 1, LastLayer: 4,
            Decoder: { StreamWeights: true, PhaseWeights: true, SliceWeightRows: true,
                Part: null, Parts: null, Heads: null, Neurons: null, Tokens: null } }]);

        var serial = await ReadAsync(consecutive, resident, retry: 1);
        Require(serial.Nodes.Select(n => n.Level).SequenceEqual([0, 1, 1, 2]) &&
            serial.Nodes.All(n => n.Decoder == null) && serial.Nodes[0].Predecessors.Count == 0);
        for (int i = 1; i < serial.Nodes.Count; ++i)
            Require(serial.Nodes[i].Predecessors.SequenceEqual([serial.Nodes[i - 1].SubtaskId]));

        var parallel = await ReadAsync(shared, streamed);
        Require(parallel.Nodes is [{ Decoder: { StreamWeights: true, PhaseWeights: false, Part: 1, Parts: 2,
            Heads: 8, Neurons: 384, Tokens: 3072 } }, { Decoder: { Part: 2, Parts: 2,
                Heads: null, Neurons: 640, Tokens: 5120 } }]);
        Require(parallel.Nodes.All(n => n is { Level: 0, Predecessors.Count: 0, FirstLayer: 1, LastLayer: 4 }));

        var encoded = await ReadAsync(shared, resident, encoder: true, retry: 1);
        var producers = encoded.Nodes.Where(n => n.Stage == 0).ToArray();
        var consumers = encoded.Nodes.Where(n => n.Stage == 1).ToArray();
        Require(producers.Length == 3 && producers.All(n => n.Level == 0 && n.Predecessors.Count == 0) &&
            consumers.Length == 3 && consumers.All(n => n.Level == 1 && n.Decoder?.Parts == 2));
        Require(consumers.Take(2).All(n => n.Predecessors.SequenceEqual(producers.Select(p => p.SubtaskId))) &&
            consumers[2].Predecessors.SequenceEqual([consumers[1].SubtaskId]));

        var predicted = await ReadAsync(shared, resident, codec: true, retry: 0);
        var active = predicted.Nodes.Where(n => n.Stage == 0 && n.ReplacedBy == null).Select(n => n.SubtaskId).ToArray();
        Require(active.Length == 2 && predicted.Nodes.Count == 9 &&
            predicted.Nodes.Where(n => n.Stage == 1).All(n => n.Level == 1 && n.Predecessors.SequenceEqual(active)));
        foreach (var output in predicted.Nodes.Where(n => n.Stage == 2))
            Require(output.Level == 2 && output.Predecessors.SequenceEqual([predicted.Nodes.Single(n =>
                n.Stage == 1 && n.ItemIndex == output.ItemIndex).SubtaskId]));

        var sequential = await ReadAsync(consecutive, resident, codec: true);
        Require(sequential.Nodes.Select(n => n.Level).SequenceEqual([0, 1, 2, 3, 3, 3, 4, 4, 4]));
        Require(sequential.Nodes.Where(n => n.Stage == 1).All(n =>
            n.Predecessors.SequenceEqual([sequential.Nodes[2].SubtaskId])));

        var recovery = await ReadAsync(shared, resident, codec: true, restart: true);
        var failed = recovery.Nodes.Single(n => n.Stage == 1 && n.Status == SubtaskStatus.Failed);
        var obsolete = recovery.Nodes.Single(n => n.Stage == 2 && n.Status == SubtaskStatus.Failed);
        var resumed = recovery.Nodes.Single(n => n.SubtaskId == failed.ReplacedBy);
        Require(obsolete.ReplacedBy == resumed.SubtaskId && obsolete.Predecessors.SequenceEqual([failed.SubtaskId]) &&
            resumed.Predecessors.SequenceEqual([failed.SubtaskId]) && resumed.Attempt == 2);
        Console.WriteLine("PASS decoder topology, local phases, parallel reductions, folded ranks, retries, encoder and codec, 2 SQL statements each.");

        async Task<TaskTopologyDto> ReadAsync(LayerRange[] layers, Workload workload,
            bool encoder = false, bool codec = false, int retry = -1, int retired = 0, bool restart = false)
        {
            var task = Jobs(0);
            var stages = encoder || codec ? ResultPlan(task, encoder ? 2 : 3, 3) : [];
            foreach (var stage in stages)
            {
                stage.TopologyLevel = stage.Index;
                if (stage.Index > 0) stage.PredecessorIndicesJson = JsonSerializer.Serialize(new[] { stage.Index - 1 });
                if (stage.Index == (encoder ? 1 : 0)) continue;
                for (int shard = 0; shard < 3; ++shard)
                    task.Subtasks.Add(new Subtask
                    {
                        ExecutionStage = stage, Pipeline = true, ShardIndex = shard, ShardCount = 3,
                        ExecutionSpecJson = """{"runMode":"pipeline"}""", CreatedAt = Now
                    });
            }
            var job = new ClusterJob(task.Id, model, workload, layers, 1, 0, 0, 0, 1 << 20);
            for (int i = 0; i < layers.Length; ++i)
            {
                var part = new LanguageStageDto(model.Repository, model.Commit, i, layers.Length,
                    layers[i].Start, layers[i].Count, 4, GiB, GiB, 0);
                var member = Create();
                if (i == retry)
                {
                    var replacement = Create();
                    member.ReplacedById = replacement.Id;
                    member.Status = SubtaskStatus.Failed;
                    replacement.PriorAttempts = 1;
                }

                Subtask Create()
                {
                    var row = LanguageStages.Create(job, part, null, Now,
                        source: i == 0 ? new LanguageParameters("private input") : null);
                    if (stages.Length > 0) row.ExecutionStage = stages[encoder ? 1 : 0];
                    task.Subtasks.Add(row);
                    return row;
                }
            }
            for (int i = 1; i <= retired; i++)
                task.Subtasks.Add(new Subtask
                {
                    Cooperative = true, ShardIndex = i, ShardCount = retired + 1,
                    ReplacedById = task.Subtasks.First().Id, ExecutionSpecJson = """{"runMode":"language-stage"}""",
                    ExecutionStateJson = """{"phase":"repartitioned"}""", CreatedAt = Now
                });
            if (restart)
            {
                var producer = task.Subtasks.Single(r => r.ExecutionStage == stages[1] && r.ShardIndex == 0);
                producer.PriorAttempts = 1;
                foreach (var stage in stages.Skip(1))
                    task.Subtasks.Add(new Subtask
                    {
                        ExecutionStage = stage, Pipeline = true, ShardCount = 3, Status = SubtaskStatus.Failed,
                        ExecutionSpecJson = """{"runMode":"pipeline"}""", CreatedAt = Now, ReplacedById = producer.Id
                    });
            }
            db.Tasks.Add(task);
            await SaveAsync(db);
            database.Sql.Reset();
            if (encoder) database.Sql.CaptureSelectTag = "TaskEvidence.Graph";
            if (retired > 0) database.Sql.CaptureNextSelect = true;
            var result = Present(await evidence.TopologyAsync(Requester, task.Id, _ct));
            var statements = database.Sql.Statements;
            Require(statements.Length == 2 && statements.All(s =>
                !s.Contains("[Params]") && !s.Contains("[MediaDecoderJson]") && !s.Contains("[ResultData]")));
            if (encoder) await database.Sql.InspectPlanAsync("decoder graph", db, _ct);
            if (retired > 0) await database.Sql.InspectPlanAsync("decoder summary", db, _ct);
            var response = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
            Require(!response.Contains("private", StringComparison.OrdinalIgnoreCase) &&
                !response.Contains(model.Commit) && response.Contains("\"decoder\"") == result.Nodes.Any(n => n.Decoder != null));
            return result;
        }
    }
}
