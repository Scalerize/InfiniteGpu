using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Contracts.Models;

var tests = new (string Name, Action Run)[]
{
    ("training shards cover every sample exactly once", TestShardCoverage),
    ("execution plan accepts a valid DAG", TestValidDag),
    ("execution plan rejects a cycle", TestCycle)
};
foreach (var test in tests)
{
    test.Run();
    Console.WriteLine($"PASS {test.Name}");
}

static void TestShardCoverage()
{
    for (var samples = 2; samples <= 101; samples++)
    for (var shards = 1; shards <= Math.Min(samples, 13); shards++)
    {
        var covered = new List<int>();
        for (var shard = 0; shard < shards; shard++)
        {
            var range = TrainingShardPlanner.ComputeRange(samples, shard, shards);
            covered.AddRange(Enumerable.Range(range.Offset, range.Count));
        }
        Assert(covered.SequenceEqual(Enumerable.Range(0, samples)), $"Invalid coverage for {samples}/{shards}.");
    }
}

static void TestValidDag() => ExecutionPlanValidator.Validate(Plan(new[]
{
    Stage(0), Stage(1, 0), Stage(2, 0), Stage(3, 1, 2)
}));

static void TestCycle()
{
    try
    {
        ExecutionPlanValidator.Validate(Plan(new[] { Stage(0, 1), Stage(1, 0) }));
        throw new Exception("Cycle was accepted.");
    }
    catch (ArgumentException) { }
}

static ExecutionPlanSubmissionDto Plan(IReadOnlyList<ExecutionStageSubmissionDto> stages) => new()
{
    TaskId = Guid.NewGuid(), CompilerSubtaskId = Guid.NewGuid(), SourceModelSha256 = new string('a', 64), Stages = stages
};

static ExecutionStageSubmissionDto Stage(int index, params int[] predecessors) => new()
{
    Index = index, ModelBlobUri = $"https://example.test/{index}.onnx", ModelSha256 = new string('b', 64),
    ModelSizeBytes = 1, PredecessorIndices = predecessors, IsTerminal = index == 3
};

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
