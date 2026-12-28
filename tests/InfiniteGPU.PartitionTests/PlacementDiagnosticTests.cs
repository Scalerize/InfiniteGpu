using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class PlacementDiagnosticTests
{
    [Fact]
    public void LocalEventOmitsPathsIdentifiersAndFreeFormProviderText()
    {
        using var listener = new Listener();
        RegionDiagnostics.Record([
            new(0, 62991, RegionPhase.Backward, new(Processor.Gpu, "DmlExecutionProvider"),
                new(Processor.Unverified, "synthetic-token"), RegionOutcome.PlacementNotVerified,
                12, 8, TimeSpan.FromTicks(3), TimeSpan.FromTicks(2)),
            new(0, 62991, RegionPhase.Backward, new(Processor.Cpu, "C:/bad/model?signature=x"),
                new(Processor.Cpu, "CPUExecutionProvider"), RegionOutcome.Executed,
                12, 8, TimeSpan.FromTicks(4), TimeSpan.FromTicks(9))
        ]);
        Assert.Empty(listener.Errors);
        var events = listener.Events.ToArray();
        Assert.Equal(2, events.Length);
        Assert.Equal(12, events[0].Length);
        Assert.Equal((int)RegionPhase.Backward, events[0][2]);
        Assert.Equal("DmlExecutionProvider", events[0][4]);
        Assert.Equal("Unverified", events[0][6]);
        Assert.Equal((int)RegionOutcome.PlacementNotVerified, events[0][7]);
        Assert.Equal("Unverified", events[1][4]);
        Assert.Equal("CPUExecutionProvider", events[1][6]);
        Assert.Equal([12L, 8L, 4L, 9L], events[1].Skip(8).Cast<long>().ToArray());
    }

    [Fact]
    public void RemoteEventContainsOnlyMeteringCountsAndCanonicalOperatorNames()
    {
        using var listener = new Listener();
        var program = new Runtime.TensorRegion([new(ScalarType.Float32, [2])],
            [new(new TensorOperation(OperationKind.Sin), [0]), new(new TensorOperation(OperationKind.Mul), [1, 0])],
            [2], 64);
        RegionDiagnostics.RecordDelegation(62991, new(5, 2, RegionPhase.Backward, Processor.Gpu,
            false, true, 256, 132, 0, TimeSpan.FromTicks(75)), program);
        Assert.Empty(listener.Errors);
        var all = listener.Events.ToArray();
        Assert.Equal(3, all.Length);
        Assert.Equal(new object?[] { 5, 2, (int)RegionPhase.Backward, (int)Processor.Gpu,
            false, true, 256L, 132L, 0L, 75L, 62991 }, all[0]);
        Assert.Equal(new object?[] { 62991, 5, 0, "Sin" }, all[1]);
        Assert.Equal(new object?[] { 62991, 5, 1, "Mul" }, all[2]);
    }

    private sealed class Listener : EventListener
    {
        public ConcurrentQueue<object?[]> Events { get; } = new();
        public ConcurrentQueue<string> Errors { get; } = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "InfiniteGPU-Regions") EnableEvents(source, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs args)
        {
            if (args.EventId == 0) Errors.Enqueue(args.Message ?? "Invalid event");
            if (args.Payload is { Count: >= 2 } values && args.EventId switch
            {
                1 => values[1] is 62991,
                2 => values[^1] is 62991,
                3 => values[0] is 62991,
                _ => false
            })
                Events.Enqueue(values.ToArray());
        }
    }
}
