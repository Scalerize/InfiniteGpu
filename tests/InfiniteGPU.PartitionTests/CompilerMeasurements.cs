using System.Diagnostics;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class CompilerMeasurements(ITestOutputHelper output)
{
    [Fact]
    public void MonolithicPlan()
    {
        const int count = 80;
        var model = Chain(256).ToByteArray();
        NamedOnnxValue[] inputs = [Input("x0", new float[64], 1, 64)];
        for (int i = 0; i < 10; ++i)
            Compiler.Compile(model, inputs, 8L << 30);
        double[] durations = new double[count];
        var before = GC.GetAllocatedBytesForCurrentThread();
        var gen0 = GC.CollectionCount(0);
        for (int i = 0; i < count; ++i)
        {
            var start = Stopwatch.GetTimestamp();
            var plan = Compiler.Compile(model, inputs, 8L << 30);
            durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (plan.Count != 1) throw new InvalidOperationException("Expected a single stage.");
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Sort(durations);
        output.WriteLine($"256 nodes, 80 iterations, p50 {durations[39]:F3} ms, p95 {durations[75]:F3} ms, p99 {durations[79]:F3} ms, {bytes / count} bytes/op, gen0 {GC.CollectionCount(0)-gen0}");
    }
}
