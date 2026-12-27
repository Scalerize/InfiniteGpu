using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    [BridgeTheory]
    [InlineData("generation-causal")]
    [InlineData("generation-seq2seq")]
    [InlineData("generation-image")]
    [InlineData("generation-audio")]
    public async Task GenerationOverIndependentRequestsAndIterationGroups(string sample)
    {
        var (root, graph, initial) = await LoadProcessorAsync(sample);

        NamedOnnxValue[] Feed(int offset, int rows) => ProcessorFixture.GenerationInputs(initial, offset, rows);
        var all = Feed(0, ProcessorFixture.Rows);
        var expected = Inference.Run(graph, all);
        int oracleRows = ProcessorFixture.VerifyGeneration(root, all,
            expected.ToDictionary(p => p.Key, p => p.Value.AsTensor<long>()));
        log.WriteLine($"{sample} PyTorch rows={oracleRows} ORT rows={ProcessorFixture.Rows}");

        // Check the two axes separately before composing them. The third plan
        // puts three uneven input shards through three intervals of 2, 1, 1.
        foreach ((int count, int batches) in new[] { (2, 3), (3, 1), (4, 3) })
        {
            var stages = IterationGroupTests.Compile(graph, Feed(0, 5), count, batches);
            if (count > 2) IterationGroupTests.VerifyPlan(stages, count);
            (int Offset, int Count)[] ranges = batches == 1 ? [(0, 5)] : RecurrentRowTests.Ranges();
            var results = ranges.Select(range =>
                Inference.Compare(graph, stages, Feed(range.Offset, range.Count))).ToArray();
            foreach ((string name, var value) in expected)
                Assert.Equal(value.AsTensor<long>().ToArray(),
                    results.SelectMany(run => run[name].AsTensor<long>()).ToArray());
            log.WriteLine($"{sample} batches={batches} stages={count} programs={stages.Count(s => s.ProgramIndex == null)} " +
                $"bodyBytes={stages[1].ModelBytes.Length} originalRows=5 tokensAndLengths=exact");
        }
    }
}
